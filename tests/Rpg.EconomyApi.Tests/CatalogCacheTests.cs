using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Contracts.Cards;
using Rpg.Economy.Cards;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Redis;
using Testcontainers.Redis;
using static Rpg.EconomyApi.Tests.Infrastructure.CardFixtures;
using CardFixtures = Rpg.EconomyApi.Tests.Infrastructure.CardFixtures;

namespace Rpg.EconomyApi.Tests;

/// <summary>Spec read-optimization 2.4 (F4, F8, F9, F11, F16): the catalogs in Redis, overwritten by a publish and never expiring.</summary>
[Collection(StackCollection.Name)]
public class CatalogCacheTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<EconomyFactory> FactoryAsync(string? redis = null, string? database = null, bool connects = true)
    {
        var factory = await EconomyFactory.CreateAsync(stack, redis: redis, database: database);
        await SeedAsync(factory);
        if (connects)
        {
            await factory.RedisConnectedAsync();
            await Eventually.TrueAsync(async () => await StoredRevisionAsync(factory) == await RevisionAsync(factory), "the catalogs are in Redis");
        }

        return factory;
    }

    private static Catalogs Of(EconomyFactory factory) => factory.Services.GetRequiredService<Catalogs>();

    private static StackExchange.Redis.IDatabase Redis(EconomyFactory factory) =>
        factory.Services.GetRequiredService<RedisConnection>().Database();

    private static Task<long> RevisionAsync(EconomyFactory factory) => factory.ScalarAsync<long>("SELECT revision FROM catalog_revision");

    /// <summary>The older of the two entries' revisions; -1 when one is missing.</summary>
    private static async Task<long> StoredRevisionAsync(EconomyFactory factory)
    {
        var cards = await Redis(factory).HashGetAsync(Of(factory).CardsKey, "v");
        var packs = await Redis(factory).HashGetAsync(Of(factory).PacksKey, "v");
        return cards.IsNull || packs.IsNull ? -1 : Math.Min((long)cards, (long)packs);
    }

    private static Task ClearAsync(EconomyFactory factory) =>
        Redis(factory).KeyDeleteAsync([Of(factory).CardsKey, Of(factory).PacksKey]);

    private static int EpicDust(CatalogResponse catalog) => catalog.Cards.First(c => c.Rarity == CardRarities.Epic).DustValue;

    private static Task<CardResult<CardRate>> PutEpicAsync(EconomyFactory factory, int dust) =>   // another process' write: no Redis
        factory.Services.GetRequiredService<CardStore>().PutRateAsync(new CardRateRequest(CardRarities.Epic, dust, dust * 4), Guid.NewGuid(),
            "other", DateTimeOffset.UtcNow, 100_000, Ct);

    /// <summary>Holds <paramref name="table"/> so that every read of it waits.</summary>
    private static async Task<NpgsqlTransaction> HoldAsync(EconomyFactory factory, string table)
    {
        var connection = await factory.Data.OpenConnectionAsync(Ct);
        var transaction = await connection.BeginTransactionAsync(Ct);
        await using var command = new NpgsqlCommand($"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE", connection, transaction);
        await command.ExecuteNonQueryAsync(Ct);
        return transaction;
    }

    private static async Task ReleaseAsync(NpgsqlTransaction held)
    {
        var connection = held.Connection!;
        await held.RollbackAsync(Ct);
        await connection.DisposeAsync();
    }

    private static Task WaitingOnAsync(EconomyFactory factory, string table) => Eventually.TrueAsync(async () =>
        await factory.ScalarAsync<long>("SELECT count(*) FROM pg_locks WHERE NOT granted AND relation = $1::text::regclass", table) > 0,
        $"a read waits for {table}");

    [Fact]
    public async Task CatalogEntries_HaveNoTtl_AndOtherDatabasesHaveTheirOwn()
    {
        await using var factory = await FactoryAsync();
        await using var other = await FactoryAsync();

        Assert.Null(await Redis(factory).KeyTimeToLiveAsync(Of(factory).CardsKey));
        Assert.Null(await Redis(factory).KeyTimeToLiveAsync(Of(factory).PacksKey));
        Assert.NotEqual(Of(factory).CardsKey, Of(other).CardsKey);
        Assert.NotEqual(Of(factory).PacksKey, Of(other).PacksKey);
    }

    [Fact]
    public async Task EveryPublish_RaisesTheRevision_AndARefusedOrUnchangedOneDoesNot()
    {
        await using var factory = await FactoryAsync();
        var admin = factory.Player("designer", PlayerAuth.EconomyAdminRole).Client;
        var store = factory.Services.GetRequiredService<CardStore>();
        var start = await RevisionAsync(factory);

        await store.SeedCatalogAsync(Catalog(), DateTimeOffset.UtcNow, Ct);
        await store.SeedEconomyAsync(CardFixtures.Economy(), 100_000, 100_000, DateTimeOffset.UtcNow, Ct);
        await Assert.ThrowsAsync<Rpg.Client.GameServerApiException>(() => admin.PutCardRateAsync(new CardRateRequest("shiny", 1, 2), Ct));
        Assert.Equal(start, await RevisionAsync(factory));

        await admin.PutCardRateAsync(new CardRateRequest(CardRarities.Epic, 120, 480), Ct);
        Assert.Equal((start + 1, start + 1), (await RevisionAsync(factory), await StoredRevisionAsync(factory)));
        await admin.PutPackTypeAsync(CardFixtures.Economy().Packs[0] with { PriceGems = 130 }, Ct);
        Assert.Equal((start + 2, start + 2), (await RevisionAsync(factory), await StoredRevisionAsync(factory)));
        await store.SeedCatalogAsync(Catalog() with { CatalogHash = "fixture-next" }, DateTimeOffset.UtcNow, Ct);
        Assert.Equal(start + 3, await RevisionAsync(factory));
    }

    /// <summary>F16: a publish overwrites, so no reader ever finds the entry missing; another process sees it at once.</summary>
    [Fact]
    public async Task Publish_NeverEmptiesTheEntry_AndEveryProcessServesIt()
    {
        var database = await stack.NewDatabaseAsync();
        await using var factory = await FactoryAsync(database: database);
        await using var second = await FactoryAsync(database: database);
        var admin = factory.Player("designer", PlayerAuth.EconomyAdminRole).Client;
        var player = second.Player("reader").Client;
        using var done = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            var missing = 0;
            while (!done.IsCancellationRequested)
            {
                missing += await Redis(factory).KeyExistsAsync([Of(factory).CardsKey, Of(factory).PacksKey]) == 2 ? 0 : 1;
            }

            return missing;
        }, Ct);

        for (var dust = 101; dust <= 120; dust++)
        {
            await admin.PutCardRateAsync(new CardRateRequest(CardRarities.Epic, dust, dust * 4), Ct);
            Assert.Equal(dust, EpicDust(await player.GetCardCatalogAsync(Ct)));
        }

        await done.CancelAsync();
        Assert.Equal(0, await watcher);
        Assert.Equal((0L, 0L), (Of(factory).Fills, Of(second).Fills));   // nobody read Postgres for a player
    }

    [Fact]
    public async Task RacingPublishes_LeaveTheNewest()
    {
        var database = await stack.NewDatabaseAsync();
        await using var factory = await FactoryAsync(database: database);
        await using var second = await FactoryAsync(database: database);
        var admins = new[] { factory, second }.Select(f => f.Player("designer", PlayerAuth.EconomyAdminRole).Client).ToArray();

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => i % 4 < 2
            ? (Task)admins[i % 2].PutCardRateAsync(new CardRateRequest(CardRarities.Epic, 100 + i, 1000), Ct)
            : admins[i % 2].PutPackTypeAsync(CardFixtures.Economy().Packs[0] with { PriceGems = 100 + i }, Ct)));

        Assert.Equal(await RevisionAsync(factory), await StoredRevisionAsync(factory));
        var truth = await factory.Services.GetRequiredService<CardStore>().ReadCatalogsAsync(Ct);
        var reader = second.Player("reader").Client;
        Assert.Equal(EpicDust(truth.Cards), EpicDust(await reader.GetCardCatalogAsync(Ct)));
        Assert.Equal(truth.Packs.Packs.Single().PriceGems, (await reader.GetPacksAsync(Ct)).Packs.Single().PriceGems);
    }

    /// <summary>F16: the entry missing, or Redis away: one Postgres read, shared by everyone who waits.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ColdCatalog_100Reads_OnePostgresRead(bool redisUp)
    {
        await using var factory = await FactoryAsync(redisUp ? null : StackFixture.Unreachable.Redis, connects: redisUp);
        var catalogs = Of(factory);
        var held = await HoldAsync(factory, "cards");
        if (redisUp)
        {
            await Task.Delay(500, Ct);   // a refill that had read before the lock has written by now
            await ClearAsync(factory);
        }

        var cards = Enumerable.Range(0, 50).Select(_ => catalogs.CardsAsync(Ct)).ToArray();
        var packs = Enumerable.Range(0, 50).Select(_ => catalogs.PacksAsync(Ct)).ToArray();
        using var gone = new CancellationTokenSource();
        var leaves = catalogs.CardsAsync(gone.Token);
        await WaitingOnAsync(factory, "cards");
        await Task.Delay(500, Ct);   // the slowest of them has asked Redis
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaves);   // one who goes away stops nobody else
        await ReleaseAsync(held);

        Assert.All(await Task.WhenAll(cards), c => Assert.Equal(Catalog().Cards.Count, c.Cards.Count));
        Assert.All(await Task.WhenAll(packs), p => Assert.Single(p.Packs));
        Assert.Equal(1, catalogs.Fills);
        if (redisUp)
        {
            Assert.Equal(await RevisionAsync(factory), await StoredRevisionAsync(factory));
            await catalogs.CardsAsync(Ct);
            Assert.Equal(1, catalogs.Fills);   // the refill serves the next one
        }
    }

    /// <summary>
    /// F18: a reader's fill read the old catalog and is slow; a publish commits and its copy is lost in a flush that breaks no
    /// connection. The old catalog goes into the empty Redis, and only the question afterwards finds it out: there is no TTL.
    /// </summary>
    [Fact]
    public async Task ASlowFill_AfterAPublishAndAFlush_EndsWithTheNewest()
    {
        await using var factory = await FactoryAsync();
        var held = await HoldAsync(factory, "pack_types");   // the fill's last read: its snapshot is taken before
        await Task.Delay(500, Ct);
        await ClearAsync(factory);
        var slow = Of(factory).CardsAsync(Ct);
        await WaitingOnAsync(factory, "pack_types");
        Assert.Null((await PutEpicAsync(factory, 150)).Problem);
        await ReleaseAsync(held);

        Assert.Equal(150, EpicDust(await slow));
        Assert.Equal(await RevisionAsync(factory), await StoredRevisionAsync(factory));
        Assert.Equal(150, EpicDust(await Of(factory).CardsAsync(Ct)));
    }

    /// <summary>F11: Redis hangs during a publish. The admin gets the answer; the write is repeated until Redis has it.</summary>
    [Fact]
    public async Task CatalogWriteFails_IsRetried()
    {
        await using var container = new RedisBuilder(StackFixture.RedisImage).Build();
        await container.StartAsync(Ct);
        await using var factory = await FactoryAsync(container.GetConnectionString() + ",abortConnect=false");
        var admin = factory.Player("designer", PlayerAuth.EconomyAdminRole).Client;

        await container.PauseAsync(Ct);
        try
        {
            await admin.PutCardRateAsync(new CardRateRequest(CardRarities.Epic, 160, 640), Ct);
            Assert.Equal(160, EpicDust(await admin.GetCardCatalogAsync(Ct)));   // Redis is skipped: Postgres
        }
        finally
        {
            await container.UnpauseAsync(Ct);
        }

        // What the paused Redis had queued is wiped, so only a repeated write can bring the entries back.
        await Task.Delay(500, Ct);
        await container.ExecAsync(["redis-cli", "FLUSHALL"], Ct);
        await Eventually.TrueAsync(async () =>
        {
            try
            {
                return await StoredRevisionAsync(factory) == await RevisionAsync(factory);
            }
            catch (Exception ex) when (RedisConnection.IsError(ex))
            {
                return false;
            }
        }, "the catalogs are written again");
        Assert.Equal(160, EpicDust(await admin.GetCardCatalogAsync(Ct)));
    }

    /// <summary>A start overwrites what Redis holds at the same revision: how a row edited by hand reaches the players.</summary>
    [Fact]
    public async Task AStart_WritesPostgresState_AgainAtTheSameRevision()
    {
        var database = await stack.NewDatabaseAsync();
        await using (var before = await FactoryAsync(database: database))
        {
            await before.ExecuteAsync("UPDATE card_rates SET dust_value = 170 WHERE rarity = 'epic'");
            Assert.NotEqual(170, EpicDust(await Of(before).CardsAsync(Ct)));
        }

        await using var after = await EconomyFactory.CreateAsync(stack, database: database);
        var catalogs = Of(after);
        await Eventually.TrueAsync(async () => EpicDust(await catalogs.CardsAsync(Ct)) == 170, "the start wrote the catalogs");
        Assert.Equal(0, catalogs.Fills);   // from Redis, before a player had to fetch it
    }

    /// <summary>F8: Redis holds a higher revision than a restored database: Postgres is right, and later publishes go on from there.</summary>
    [Fact]
    public async Task ARestoredDatabase_OverwritesTheNewerEntries()
    {
        await using var factory = await FactoryAsync();
        var admin = factory.Player("designer", PlayerAuth.EconomyAdminRole).Client;
        await admin.PutCardRateAsync(new CardRateRequest(CardRarities.Epic, 180, 720), Ct);
        var before = await RevisionAsync(factory);
        await factory.ExecuteAsync("DELETE FROM card_rates WHERE rarity = 'epic' AND dust_value = 180");   // the older backup
        await factory.ExecuteAsync("UPDATE catalog_revision SET revision = 2");
        Assert.Equal(180, EpicDust(await admin.GetCardCatalogAsync(Ct)));

        Assert.True(await Of(factory).RefreshAsync());   // what a start and a reconnect do

        Assert.True(before > 2);
        Assert.Equal(2, await StoredRevisionAsync(factory));
        Assert.Equal(100, EpicDust(await admin.GetCardCatalogAsync(Ct)));
        await admin.PutCardRateAsync(new CardRateRequest(CardRarities.Epic, 190, 760), Ct);
        Assert.Equal((3L, 190), (await StoredRevisionAsync(factory), EpicDust(await admin.GetCardCatalogAsync(Ct))));
    }

    /// <summary>Review fix: a bad seed file stops the host after the catalog file committed; the hosts that go on serve Redis.</summary>
    [Fact]
    public async Task ASeederThatFailsOnItsSecondFile_HasPublishedTheFirst()
    {
        await using var factory = await FactoryAsync();
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, System.Text.Json.JsonSerializer.Serialize(Catalog() with { CatalogHash = "fixture-next" },
                Rpg.Contracts.Serialization.RpgJson.Options), Ct);
            var seeder = ActivatorUtilities.CreateInstance<CardSeeder>(factory.Services,
                Microsoft.Extensions.Options.Options.Create(new CardOptions { CatalogFile = file, SeedFile = file + ".missing" }));

            await Assert.ThrowsAsync<FileNotFoundException>(() => seeder.SeedAsync(Ct));
        }
        finally
        {
            File.Delete(file);
        }

        Assert.Equal(await RevisionAsync(factory), await StoredRevisionAsync(factory));
        Assert.Equal("fixture-next", (await Of(factory).CardsAsync(Ct)).CatalogHash);
        Assert.Equal(0, Of(factory).Fills);
    }

    [Fact]
    public async Task TheCacheMetrics_ReplaceTheOldOnes_AndStartAtZero()
    {
        await using var factory = await FactoryAsync();
        await Of(factory).CardsAsync(Ct);

        var text = await factory.PollMetricsAsync(t => t.Contains("rpg_cache_requests_total"));

        foreach (var cache in new[] { Catalogs.CardsCache, Catalogs.PacksCache })
        {
            Assert.Matches($"rpg_cache_requests_total\\{{[^}}]*cache=\"{cache}\"[^}}]*result=\"error\"[^}}]*\\}} 0", text);
            Assert.Matches($"rpg_cache_writes_total\\{{[^}}]*cache=\"{cache}\"[^}}]*result=\"written\"[^}}]*\\}} [1-9]", text);
        }

        Assert.DoesNotContain("rpg_card_catalog_reads", text);
        Assert.DoesNotContain("rpg_cache_errors", text);
    }
}
