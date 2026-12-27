using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Cards;
using Rpg.Contracts.Economy;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Redis;
using Testcontainers.PostgreSql;
using static Rpg.EconomyApi.Tests.Infrastructure.EconomyFixtures;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec economy-split E1, E17 (PR 4a): every economy endpoint served by the service over its own database, through the game's
/// own client (the paths are the API's, so 4b's proxy forwards them unchanged). The card rules themselves are tested in the
/// API suite over the same library until 4b moves those tests here.
/// </summary>
[Collection(StackCollection.Name)]
public class EndpointTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Name([System.Runtime.CompilerServices.CallerMemberName] string test = "") => $"{test}-{Guid.NewGuid():N}";

    private static async Task<EconomyFactory> SeededAsync(StackFixture stack, string? redis = null)
    {
        var factory = await EconomyFactory.CreateAsync(stack, redis: redis);
        await SeedAsync(factory);
        if (redis is null)
        {
            await factory.RedisConnectedAsync();
            await factory.Services.GetRequiredService<Catalogs>().RefreshAsync();   // the catalogs are in Redis from here
        }

        return factory;
    }

    private static async Task<AccountActionRequest> FencedAsync(GameServerClient client, long session) =>
        new(Guid.NewGuid(), session, (await client.GetCollectionAsync(Ct)).AccountVersion);

    /// <summary>Buy, open, dust and craft, with the wallet and the collection reading Economy's own rows; a replay pays nothing twice.</summary>
    [Fact]
    public async Task TheAccountActions_Work_OverEconomysOwnTables()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 1000, dust: 5000);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;

        var buyKey = Guid.NewGuid();
        var version = (await client.GetCollectionAsync(Ct)).AccountVersion;
        var bought = await client.BuyPackAsync(StarterPack, new PackBuyRequest(buyKey, 2, session, version), Ct);
        var replay = await client.BuyPackAsync(StarterPack, new PackBuyRequest(buyKey, 2, session, version), Ct);
        // Craft and dust before the opening: a pack may hold item.l1 itself (then the craft would be 1406, not owned twice).
        var crafted = await client.CraftCardAsync("item.l1", await FencedAsync(client, session), Ct);
        var dusted = await client.DustCardAsync("item.l1", await FencedAsync(client, session), Ct);
        var opened = await client.OpenPackAsync(StarterPack, await FencedAsync(client, session), Ct);
        var wallet = await client.GetWalletAsync(Ct);
        var collection = await client.GetCollectionAsync(Ct);

        Assert.Equal((200, 200), (bought.GemsSpent, replay.GemsSpent));
        Assert.Equal(5, opened.Cards.Count);
        Assert.Equal(1600, crafted.DustSpent);
        Assert.Equal(400, dusted.DustGained);
        Assert.Equal(800, wallet.Gems);
        Assert.Equal(wallet.Gems, collection.Gems);
        Assert.Equal(1, collection.OwnedPacks.Single(p => p.PackId == StarterPack).Count);
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM pack_ledger WHERE player_id = $1 AND delta > 0", player));
    }

    [Fact]
    public async Task TheCatalogAndPacks_AreServed_AndCachedUnderEconomysPrefix()
    {
        await using var factory = await SeededAsync(stack);
        var (client, _) = factory.Player(Name());

        var catalog = await client.GetCardCatalogAsync(Ct);
        var packs = await client.GetPacksAsync(Ct);
        var again = await client.GetCardCatalogAsync(Ct);

        Assert.Equal(Catalog().Cards.Count, catalog.Cards.Count);
        Assert.Equal(StarterPack, packs.Packs.Single().PackId);
        Assert.Equal(catalog.Cards.Count, again.Cards.Count);
        var redis = factory.Services.GetRequiredService<RedisConnection>().DatabaseIfConnected!;
        var cache = factory.Services.GetRequiredService<Catalogs>();
        Assert.True(await redis.KeyExistsAsync(cache.CardsKey));
        Assert.True(await redis.KeyExistsAsync(cache.PacksKey));
        Assert.StartsWith("economy:", cache.CardsKey);
    }

    /// <summary>F22: the caches flushed (Economy's keys deleted): the catalog is read from Postgres and refilled.</summary>
    [Fact]
    public async Task Economy_RedisFlushed()
    {
        await using var factory = await SeededAsync(stack);
        var (client, _) = factory.Player(Name());
        var cards = (await client.GetCardCatalogAsync(Ct)).Cards.Count;
        var redis = factory.Services.GetRequiredService<RedisConnection>().DatabaseIfConnected!;
        var cache = factory.Services.GetRequiredService<Catalogs>();
        await redis.KeyDeleteAsync([cache.CardsKey, cache.PacksKey]);

        Assert.Equal(cards, (await client.GetCardCatalogAsync(Ct)).Cards.Count);
        Assert.True(await redis.KeyExistsAsync(cache.CardsKey));
    }

    /// <summary>F22's other half: Redis unreachable degrades readiness and nothing else. A purchase and a payout never use it
    /// (spec read-optimization F10).</summary>
    [Fact]
    public async Task RedisDown_EveryPathIsServedFromPostgres()
    {
        await using var factory = await SeededAsync(stack, redis: StackFixture.Unreachable.Redis);
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 105);
        await BossRulesAsync(factory);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;

        Assert.Equal(Catalog().Cards.Count, (await client.GetCardCatalogAsync(Ct)).Cards.Count);
        Assert.Equal(105, (await client.GetWalletAsync(Ct)).Gems);
        var version = (await client.GetCollectionAsync(Ct)).AccountVersion;
        await client.BuyPackAsync(StarterPack, new PackBuyRequest(Guid.NewGuid(), 1, session, version), Ct);
        Assert.Equal((5L, 1), ((await client.GetWalletAsync(Ct)).Gems, (await client.GetUnopenedPacksAsync(Ct)).Count));
        await factory.Handler.HandleBatchAsync(
            [KafkaFacts.Verified(player, Guid.NewGuid(), 2, new Rpg.Contracts.Battle.BattleFacts("enc.boss", ["boss.lich"], ["warrior"]))], Ct);
        Assert.Equal(15, (await client.GetWalletAsync(Ct)).Gems);
        using var ready = await factory.CreateClient().GetAsync("/health/ready", Ct);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);   // Degraded still serves
        Assert.Contains("\"redis\"", await ready.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>Spec account-session over Economy: a new login replaces the old session; the old one's decisions are 1412.</summary>
    [Fact]
    public async Task AccountSession_ANewLogin_FencesTheOld()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 500);
        var old = (await client.StartAccountSessionAsync(Ct)).Session;
        var current = (await client.StartAccountSessionAsync(Ct)).Session;

        var refused = await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.BuyPackAsync(StarterPack, new PackBuyRequest(Guid.NewGuid(), 1, old, 0), Ct));

        Assert.Equal((ApiErrors.AccountSessionReplaced, current), (refused.ErrorCode, refused.Problem!.CurrentSession));
        Assert.Equal(500, (await client.GetWalletAsync(Ct)).Gems);
    }

    /// <summary>The rules admin needs economy-admin (1302); the cycle reset finds players in Economy's accounts.</summary>
    [Fact]
    public async Task TheRulesAdmin_NeedsTheRole_AndWorksOverAccounts()
    {
        await using var factory = await SeededAsync(stack);
        var (player, playerId) = factory.Player(Name());
        var (admin, _) = factory.Player(Name(), PlayerAuth.EconomyAdminRole);
        await GrantAsync(factory, playerId);

        var refused = await Assert.ThrowsAsync<GameServerApiException>(() =>
            player.PutRewardRuleAsync(new RewardRuleRequest("boss/boss.lich", "gems", 25), Ct));
        var rule = await admin.PutRewardRuleAsync(new RewardRuleRequest("boss/boss.lich", "gems", 25), Ct);
        var listed = await admin.ListRewardRulesAsync(Ct);
        var reset = await admin.ResetRewardCycleAsync(new RewardCycleResetRequest("boss/boss.lich", playerId), Ct);
        var unknown = await Assert.ThrowsAsync<GameServerApiException>(() =>
            admin.ResetRewardCycleAsync(new RewardCycleResetRequest("boss/boss.lich", Guid.NewGuid()), Ct));
        var packTypes = await admin.ListPackTypesAsync(Ct);

        Assert.Equal(ApiErrors.AdminRequired, refused.ErrorCode);
        Assert.Equal(25, rule.Amount);
        Assert.Contains(listed.Rules, r => r.ChallengeId == "boss/boss.lich");
        Assert.NotNull(reset);
        Assert.Equal(ApiErrors.RewardTargetUnknown, unknown.ErrorCode);
        Assert.Contains(packTypes.PackTypes, p => p.PackId == StarterPack);
    }

    /// <summary>Spec pack-shop 2.5 over Economy: a retired pack type with a refund pays its unopened packs back once.</summary>
    [Fact]
    public async Task Refunds_PayRetiredPacksBack_Once()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        var (admin, _) = factory.Player(Name(), PlayerAuth.EconomyAdminRole);
        await GrantAsync(factory, player, gems: 300);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        var version = (await client.GetCollectionAsync(Ct)).AccountVersion;
        await client.BuyPackAsync(StarterPack, new PackBuyRequest(Guid.NewGuid(), 2, session, version), Ct);
        var pack = EconomySeed().Packs.Single();
        await admin.PutPackTypeAsync(pack with { Retired = true, RefundUnopened = true }, Ct);

        var first = await client.RefundPacksAsync(new PackRefundsRequest(session), Ct);
        var second = await client.RefundPacksAsync(new PackRefundsRequest(session), Ct);

        Assert.Equal((2, 200), (first.Refunded.Single().Count, first.Refunded.Single().GemsRefunded));
        Assert.Empty(second.Refunded);
        Assert.Equal(300, (await client.GetWalletAsync(Ct)).Gems);
    }

    /// <summary>F21: Economy's database down: the account paths and the run start answer 503 1501 with a Retry-After; readiness fails.</summary>
    [Fact]
    public async Task EconomysDatabaseDown_Is503_1501()
    {
        await using var postgres = new PostgreSqlBuilder(StackFixture.PostgresImage).Build();
        await postgres.StartAsync(Ct);
        var connection = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString()) { Timeout = 3, CommandTimeout = 3 }.ConnectionString;
        await using var factory = await EconomyFactory.CreateAsync(stack, database: connection);
        await SeedAsync(factory);
        var (client, _) = factory.Player(Name());
        var session = (await client.StartAccountSessionAsync(Ct)).Session;

        await postgres.PauseAsync(Ct);
        try
        {
            var refused = await Assert.ThrowsAsync<GameServerApiException>(() => client.GetCollectionAsync(Ct));
            var buy = await Assert.ThrowsAsync<GameServerApiException>(() =>
                client.BuyPackAsync(StarterPack, new PackBuyRequest(Guid.NewGuid(), 1, session, 0), Ct));
            using var ready = await factory.CreateClient().GetAsync("/health/ready", Ct);

            Assert.Equal((HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable), (refused.StatusCode, refused.ErrorCode));
            Assert.NotNull(refused.RetryAfter);
            Assert.Equal(ApiErrors.ServiceUnavailable, buy.ErrorCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        }
        finally
        {
            await postgres.UnpauseAsync(Ct);
        }
    }
}
