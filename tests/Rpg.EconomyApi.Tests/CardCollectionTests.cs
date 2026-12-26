using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Cards;
using Rpg.Contracts.Runs;
using Rpg.Economy.Cards;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests;
using Rpg.GameServerApi.Tests.Infrastructure;
using static Rpg.EconomyApi.Tests.Infrastructure.CardFixtures;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec card-collection (slice 5): the catalog, pack opening with pity, dust and the run lock, craft, the rules admin, the run's
/// pool, idempotency and the ledger invariants. Ported from the API suite (spec economy-split 4b) onto the Economy service and its
/// own tables; the 15 tests already ported in <see cref="CardRuleTests"/> are not repeated here. A run start is Economy's
/// run-start call and a run's end its RunEnded fact (<see cref="RunCalls"/>). Real Postgres, Redis and Kafka; the
/// card fixtures, never the demo content.
/// </summary>
[Collection(StackCollection.Name)]
public class CardCollectionTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _run = Guid.NewGuid().ToString("N")[..10];

    /// <summary>
    /// A player name of this test's own, the same within the test (a second client is the same player) and new on every run.
    /// </summary>
    private string Name([System.Runtime.CompilerServices.CallerMemberName] string test = "") =>
        "c" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(test)))[..16] + _run;

    /// <summary>
    /// A seeded Economy on a database of its own. The API suite emptied the catalog caches here (their keys were shared between
    /// tests); Economy's are scoped by database, so a new database starts empty. It waits for Redis as the API suite did.
    /// </summary>
    private async Task<EconomyFactory> FactoryAsync(string? redis = null, CardCatalogFile? catalog = null)
    {
        var factory = await EconomyFactory.CreateAsync(stack, redis: redis);
        await SeedAsync(factory, catalog);
        if (redis is null)
        {
            await factory.RedisConnectedAsync();
        }

        return factory;
    }

    /// <summary>A player's client; "designer" holds the economy-admin role (the API suite's <c>Test:Admins:0</c>).</summary>
    private static Task<(GameServerClient Client, Guid PlayerId)> PlayerAsync(EconomyFactory factory, string name) =>
        Task.FromResult(name == "designer" ? factory.Player(name, PlayerAuth.EconomyAdminRole) : factory.Player(name));

    private static async Task<GameServerApiException> RefusedAsync(Func<Task> call) =>
        await Assert.ThrowsAsync<GameServerApiException>(call);

    /// <summary>Spec account-session: the client's session and the account's current version, for a call straight to the store.</summary>
    private static async Task<AccountFence> FenceOfAsync(GameServerClient client) =>
        new(await client.SessionAsync(Ct), (await client.GetCollectionAsync(Ct)).AccountVersion);

    private static async Task AddPackAsync(EconomyFactory factory, PackTypeRequest pack)
    {
        var (admin, _) = await PlayerAsync(factory, "designer");
        await admin.PutPackTypeAsync(pack, Ct);
    }

    private static Task<PackOpenResponse> OpenAsync(GameServerClient client, string pack = StarterPack, Guid? key = null) =>
        client.OpenPackAsync(pack, key ?? Guid.NewGuid(), Ct);

    /// <summary>Spec pack-shop 2.1: buys unopened packs (the gems are spent here, not at the open).</summary>
    private static Task<PackBuyResponse> BuyAsync(GameServerClient client, string pack = StarterPack, int count = 1, Guid? key = null) =>
        client.BuyPackAsync(pack, key ?? Guid.NewGuid(), count, Ct);

    /// <summary>Buys one pack, then opens it: what slice 5's single open did.</summary>
    private static async Task<PackOpenResponse> BuyAndOpenAsync(GameServerClient client, string pack = StarterPack)
    {
        await BuyAsync(client, pack);
        return await OpenAsync(client, pack);
    }

    /// <summary>Spec pack-shop 3.2: the inventory equals the pack ledger's sum per (player, pack), and never goes below 0.</summary>
    private static async Task AssertPackLedgerAsync(EconomyFactory factory) =>
        Assert.Equal(0L, await CountAsync(factory,
            """
            SELECT count(*) FROM (
              SELECT player_id, pack_id, sum(delta) AS owned FROM pack_ledger GROUP BY player_id, pack_id) l
            FULL JOIN pack_inventory i USING (player_id, pack_id)
            WHERE COALESCE(l.owned, 0) <> COALESCE(i.count, 0) OR COALESCE(i.count, 0) < 0
            """));

    /// <summary>The holdings equal the card ledger's sum per card, always 0 or 1 (spec 6, ledger invariants).</summary>
    private static async Task AssertCardLedgerAsync(EconomyFactory factory) =>
        Assert.Equal(0L, await CountAsync(factory,
            """
            SELECT count(*) FROM (
              SELECT player_id, card_id, sum(delta) AS owned FROM card_ledger GROUP BY player_id, card_id) l
            FULL JOIN card_holdings h USING (player_id, card_id)
            WHERE COALESCE(l.owned, 0) <> (CASE WHEN h.card_id IS NULL THEN 0 ELSE 1 END)
            """));

    /// <summary>Dust in the wallet equals the released dust ledger, for accounts whose dust only came through the ledger.</summary>
    private static async Task AssertDustLedgerAsync(EconomyFactory factory) =>
        Assert.Equal(0L, await CountAsync(factory,
            """
            SELECT count(*) FROM wallets w
            WHERE w.dust <> COALESCE((SELECT sum(delta) FROM wallet_ledger l WHERE l.player_id = w.player_id AND l.currency = 'dust' AND l.status = 'released'), 0)
            """));

    private static Task<long> CountAsync(EconomyFactory factory, string sql) => factory.ScalarAsync<long>(sql);

    // ---- catalog -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Catalog_IsServedWithTheRatesInForce_AndReseedingTheSameFileChangesNothing()
    {
        await using var factory = await FactoryAsync();
        var (client, _) = await PlayerAsync(factory, Name());

        var catalog = await client.GetCardCatalogAsync(Ct);
        await SeedAsync(factory);   // the same file again: the same version, no rows added

        Assert.Equal(1, catalog.CatalogVersion);
        Assert.Equal(Catalog().Cards.Count, catalog.Cards.Count);
        var legendary = catalog.Cards.Single(c => c.Id == "item.l1");
        Assert.Equal((400, 1600, false), (legendary.DustValue, legendary.CraftCost, legendary.Core));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM catalog_versions"));
        Assert.Equal(CardRarities.Mythic, catalog.Cards.Single(c => c.Id == "hero.m1").Rarity);
    }

    [Fact]
    public async Task Catalog_AChangedFile_IsANewVersion_AndAMissingCardIsRetired_ButStaysOwned()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await OwnAsync(factory, player, "item.k1");
        var smaller = new CardCatalogFile("fixture-2", [.. Catalog().Cards.Where(c => c.Id != "item.k1")]);

        await SeedAsync(factory, smaller);

        var catalog = await client.GetCardCatalogAsync(Ct);
        Assert.Equal(2, catalog.CatalogVersion);
        Assert.True(catalog.Cards.Single(c => c.Id == "item.k1").Retired);
        Assert.Contains((await client.GetCollectionAsync(Ct)).Owned, c => c.CardId == "item.k1");
        Assert.Equal(2L, await CountAsync(factory, "SELECT count(*) FROM catalog_versions"));
    }

    [Fact]
    public async Task Seeder_ACoreCardThatWouldStopBeingCore_RefusesTheWholeFile()
    {
        await using var factory = await FactoryAsync();
        var demoted = new CardCatalogFile("fixture-bad", [.. Catalog().Cards.Select(c => c.Id == "item.core1" ? c with { Core = false } : c)]);
        var removed = new CardCatalogFile("fixture-bad2", [.. Catalog().Cards.Where(c => c.Id != "hero.a")]);
        var store = factory.Services.GetRequiredService<CardStore>();

        var first = await Assert.ThrowsAsync<CatalogDemotionException>(() => store.SeedCatalogAsync(demoted, DateTimeOffset.UtcNow, Ct));
        await Assert.ThrowsAsync<CatalogDemotionException>(() => store.SeedCatalogAsync(removed, DateTimeOffset.UtcNow, Ct));

        Assert.Contains("item.core1", first.Message);
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM catalog_versions"));
    }

    /// <summary>
    /// Review fix: a reader that read the catalog before an admin's change cannot cache it after the change (the writer bumps
    /// the generation the refill is conditional on); and the keys are per database, so another database's catalog is never served.
    /// </summary>
    [Fact]
    public async Task Catalog_ARefillAfterAWrite_CachesNothing_AndEachDatabaseHasItsOwnKeys()
    {
        await using var factory = await FactoryAsync();
        await using var other = await FactoryAsync();
        var cache = factory.Services.GetRequiredService<CatalogCache>();
        var otherCache = other.Services.GetRequiredService<CatalogCache>();
        var stale = new PackListResponse([]);

        var generation = await cache.GenerationAsync();                 // a reader starts, reads the old catalog...
        await cache.InvalidateAsync(CatalogCache.PacksKey);             // ...an admin's change commits
        await cache.SetAsync(CatalogCache.PacksKey, stale, generation);

        Assert.Null(await cache.GetAsync<PackListResponse>(CatalogCache.PacksKey));
        await cache.SetAsync(CatalogCache.PacksKey, stale, await cache.GenerationAsync());
        Assert.NotNull(await cache.GetAsync<PackListResponse>(CatalogCache.PacksKey));          // a fresh refill caches
        Assert.Null(await otherCache.GetAsync<PackListResponse>(CatalogCache.PacksKey));        // not another database's
        Assert.NotEqual(cache.Scoped(CatalogCache.PacksKey), otherCache.Scoped(CatalogCache.PacksKey));
    }

    [Fact]
    public async Task Catalog_WithRedisUnreachable_StillReadsFromPostgres_AndPacksStillOpen()
    {
        await using var factory = await FactoryAsync("127.0.0.1:1,abortConnect=false,connectTimeout=200");
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 100);

        var catalog = await client.GetCardCatalogAsync(Ct);
        var opened = await BuyAndOpenAsync(client);

        Assert.Equal(1, catalog.CatalogVersion);
        Assert.Equal(5, opened.Cards.Count);
    }

    [Fact]
    public async Task Packs_ListTheirOddsPityRulesAndEligibleCards_NeverCoreOnes()
    {
        await using var factory = await FactoryAsync();
        var (client, _) = await PlayerAsync(factory, Name());

        var pack = Assert.Single((await client.GetPacksAsync(Ct)).Packs);

        Assert.Equal((StarterPack, 100, 5), (pack.PackId, pack.PriceGems, pack.CardCount));
        Assert.Equal(20, pack.PityPacks[CardRarities.Legendary]);
        Assert.Equal(15, pack.FirstGuarantees[CardRarities.Mythic]);
        Assert.Equal(CardRarities.Rare, pack.MinRarityPerPack);
        Assert.DoesNotContain(pack.CardIds, id => id.StartsWith("hero.") && CoreCharacters.Contains(id) || CoreItems.Contains(id));
        Assert.Contains("hero.m1", pack.CardIds);
    }

    // ---- opening packs -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task OpenPack_SpendsAnOwnedPack_GrantsNewCards_AndWritesEveryLedger()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 250);

        var bought = await BuyAsync(client);
        var opened = await OpenAsync(client);

        Assert.Equal((100, 150, 1), (bought.GemsSpent, bought.Gems, bought.Owned));
        Assert.Equal(5, opened.Cards.Count);
        Assert.Equal((0, 150, 0), (opened.GemsSpent, opened.Gems, opened.PacksLeft));   // spec pack-shop 2.2: gems spent at the buy
        var collection = await client.GetCollectionAsync(Ct);
        var fresh = opened.Cards.Where(c => !c.Duplicate).Select(c => c.CardId).Distinct().Order().ToList();
        Assert.Equal(fresh, collection.Owned.Select(o => o.CardId).Order().ToList());
        Assert.Equal(opened.Cards.Sum(c => c.DustGained), collection.Dust);
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM pack_openings"));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM pack_ledger WHERE reason = 'open'"));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger WHERE reason = 'pack_buy' AND delta = -100"));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger WHERE currency = 'gems'"));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM pack_ledger WHERE reason = 'open' AND delta = -1 AND opening_id IS NOT NULL"));
        Assert.Empty((await client.GetCollectionAsync(Ct)).OwnedPacks);   // a zero count is left out
        await AssertCardLedgerAsync(factory);
        await AssertDustLedgerAsync(factory);
        await AssertPackLedgerAsync(factory);
    }

    [Fact]
    public async Task OpenPack_NeverDrawsACoreCard_OrACardOutsideThePacksSets()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 100 * 40);
        for (var i = 0; i < 4; i++)
        {
            await BuyAsync(client, count: 10);
        }

        var drawn = new HashSet<string>();
        for (var i = 0; i < 40; i++)
        {
            foreach (var card in (await OpenAsync(client)).Cards)
            {
                drawn.Add(card.CardId);
            }
        }

        Assert.Empty(drawn.Intersect(CoreItems.Concat(CoreCharacters)));
        Assert.All(drawn, id => Assert.Contains(id, Catalog().Cards.Where(c => c.SetId == Descent).Select(c => c.Id)));
    }

    [Fact]
    public async Task OpenPack_BodyWithoutAKey_IsABadRequest()
    {
        await using var factory = await FactoryAsync();
        var (client, _) = await PlayerAsync(factory, Name());

        var error = await RefusedAsync(() => client.OpenPackAsync(StarterPack, Guid.Empty, Ct));

        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
    }

    [Fact]
    public async Task OpenPack_ADuplicateDuringARun_NeverTouchesTheLockedCopy()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 100);
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));
        await factory.StartRunAsync(client, player, "hero.a");
        await AddPackAsync(factory, CommonsOnly("commons", price: 10));

        await BuyAndOpenAsync(client, "commons");

        var held = (await client.GetCollectionAsync(Ct)).Owned.Single(o => o.CardId == "item.k1");
        Assert.NotNull(held.LockedByRunId);
    }

    [Fact]
    public async Task BuyPack_PriceChangedAfterTheListing_ChargesTheCurrentPrice()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 500);
        var listed = (await client.GetPacksAsync(Ct)).Packs.Single();   // fills the pack cache at 100 gems
        await AddPackAsync(factory, FromListing(listed) with { PriceGems = 150 });

        var bought = await BuyAsync(client);

        Assert.Equal(150, bought.GemsSpent);
        Assert.Equal(2, bought.PackVersion);
        Assert.Equal(350, bought.Gems);
        // Spec pack-shop 6: the buy's ledger row carries the version bought.
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM pack_ledger WHERE reason = 'buy' AND pack_version = 2 AND delta = 1"));
        Assert.Equal(150, (await (await PlayerAsync(factory, Name())).Client.GetPacksAsync(Ct)).Packs.Single().PriceGems);   // the put deleted the cache
    }

    private static PackTypeRequest FromListing(PackTypeDto p) =>
        new(p.PackId, p.PackId, p.PriceGems, p.CardCount, p.OddsPer10000, p.SetIds, false, p.PityPacks, p.FirstGuarantees, p.MinRarityPerPack);

    // ---- pity --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Pity_FirstGuarantee_LandsWithinTheFirstNPacks()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 1000);
        await AddPackAsync(factory, Pack("first2", 10, 5, new Dictionary<string, int> { [CardRarities.Common] = 10_000 },
            pity: new Dictionary<string, int> { [CardRarities.Mythic] = 30 }, first: new Dictionary<string, int> { [CardRarities.Mythic] = 2 }));

        var before = (await client.GetCollectionAsync(Ct)).Pity.SingleOrDefault(p => p.PackId == "first2");
        await BuyAsync(client, "first2", 2);
        var one = await OpenAsync(client, "first2");
        var two = await OpenAsync(client, "first2");

        Assert.Equal(28, before!.MissedPacks[CardRarities.Mythic]);   // a new player starts at pity - within
        Assert.Contains(one.Cards.Concat(two.Cards), c => c.Rarity == CardRarities.Mythic && c.Pity);
    }

    /// <summary>
    /// Review fix (spec 3.4a): the first-open head start is for a player's first open of a pack type. A pack type that gains
    /// pity later gives players who already opened it counters at 0, not the head start.
    /// </summary>
    [Fact]
    public async Task Pity_APackTypeThatGainsPityLater_GivesItsVeteransNoFirstOpenHeadStart()
    {
        await using var factory = await FactoryAsync();
        var (veteran, veteranId) = await PlayerAsync(factory, Name() + "v");
        var (newcomer, _) = await PlayerAsync(factory, Name() + "n");
        await GrantAsync(factory, veteranId, gems: 1000);
        await AddPackAsync(factory, Pack("late", 10, 5, new Dictionary<string, int> { [CardRarities.Common] = 10_000 }));
        await BuyAndOpenAsync(veteran, "late");
        await BuyAndOpenAsync(veteran, "late");
        await AddPackAsync(factory, Pack("late", 10, 5, new Dictionary<string, int> { [CardRarities.Common] = 10_000 },
            pity: new Dictionary<string, int> { [CardRarities.Legendary] = 20 },
            first: new Dictionary<string, int> { [CardRarities.Legendary] = 10 }));

        var veterans = (await veteran.GetCollectionAsync(Ct)).Pity.Single(p => p.PackId == "late").MissedPacks[CardRarities.Legendary];
        var newcomers = (await newcomer.GetCollectionAsync(Ct)).Pity.Single(p => p.PackId == "late").MissedPacks[CardRarities.Legendary];

        Assert.Equal(0, veterans);
        Assert.Equal(10, newcomers);   // a player who never opened it still gets the head start: 20 - 10
    }

    /// <summary>
    /// Review fix: a rarity with no card rate is a rules gap, never a 500. A pack that can draw it is unavailable (nothing
    /// charged), a card of it cannot be dusted or crafted, and a pack type with odds on it is refused.
    /// </summary>
    [Fact]
    public async Task ARarityWithNoCardRate_RefusesTheAction_NeverA500()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 100, dust: 10_000);
        await OwnAsync(factory, player, "item.e1");
        await AddPackAsync(factory, Pack("epics", 10, 5, new Dictionary<string, int> { [CardRarities.Epic] = 10_000 }));
        await BuyAsync(client, "epics");
        await factory.ExecuteAsync("DELETE FROM card_rates WHERE rarity = 'epic'");

        var open = await RefusedAsync(() => OpenAsync(client, "epics"));
        var buy = await RefusedAsync(() => BuyAsync(client, "epics"));   // review fix: not sold while it cannot open
        var dust = await RefusedAsync(() => client.DustCardAsync("item.e1", Guid.NewGuid(), Ct));
        var put = await RefusedAsync(() => admin.PutPackTypeAsync(Pack("epics2", 10, 5,
            new Dictionary<string, int> { [CardRarities.Epic] = 10_000 }), Ct));

        Assert.Equal((HttpStatusCode.NotFound, ApiErrors.PackUnavailable), (open.StatusCode, open.ErrorCode));
        Assert.Equal((HttpStatusCode.NotFound, ApiErrors.PackUnavailable), (buy.StatusCode, buy.ErrorCode));
        Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.CardNotCollectible), (dust.StatusCode, dust.ErrorCode));
        Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.CardRuleInvalid), (put.StatusCode, put.ErrorCode));
        var collection = await client.GetCollectionAsync(Ct);
        Assert.Equal(90, collection.Gems);   // only the buy
        Assert.Equal([new OwnedPackDto("epics", 1)], collection.OwnedPacks);   // the refused open spent nothing
    }

    [Fact]
    public async Task OpenPack_NeverReturnsAPackWithoutARareOrBetter_WhenTheGuaranteeIsOn()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 100 * 30);
        for (var i = 0; i < 3; i++)
        {
            await BuyAsync(client, count: 10);
        }

        for (var i = 0; i < 30; i++)
        {
            var opened = await OpenAsync(client);
            Assert.Contains(opened.Cards, c => c.Rarity != CardRarities.Common);
        }
    }

    // ---- buying and owning packs (spec pack-shop) ---------------------------------------------------------------------

    [Fact]
    public async Task Buy_same_key_buys_once()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 1000);
        var key = Guid.NewGuid();

        var first = await BuyAsync(client, count: 3, key: key);
        var again = await BuyAsync(client, count: 3, key: key);

        Assert.Equal(first, again);
        Assert.Equal((3, 300, 700L, 3), (first.Count, first.GemsSpent, first.Gems, first.Owned));
        var collection = await client.GetCollectionAsync(Ct);
        Assert.Equal(700, collection.Gems);
        Assert.Equal([new OwnedPackDto(StarterPack, 3)], collection.OwnedPacks);
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger WHERE reason = 'pack_buy' AND delta = -300"));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM pack_ledger WHERE reason = 'buy' AND delta = 3"));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM account_requests WHERE kind = 'pack_buy'"));
        // The same key with another count is another request.
        var other = await RefusedAsync(() => BuyAsync(client, count: 2, key: key));
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RequestKeyReused), (other.StatusCode, other.ErrorCode));
        // Review fix: a retry that lost its count (it reads as 0) is a bad request, not "key reused".
        var countless = await RefusedAsync(() => BuyAsync(client, count: 0, key: key));
        Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.CardRuleInvalid), (countless.StatusCode, countless.ErrorCode));
        await AssertPackLedgerAsync(factory);
    }

    /// <summary>
    /// Acceptance scenario 2: the buy committed but its response never reached the client (the server crashed, the connection
    /// dropped). The client retries with the key it kept, on a new server instance, and gets the stored answer; gems are spent once.
    /// </summary>
    [Fact]
    public async Task Buy_replayed_after_commit_spends_once()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 250);
        var key = Guid.NewGuid();
        var store = factory.Services.GetRequiredService<CardStore>();

        // The commit, with no HTTP response: straight through the store, as the crashed request did.
        var committed = await store.BuyPacksAsync(player, Name(), StarterPack, 2, 10, key, await FenceOfAsync(client),
            DateTimeOffset.UtcNow, Ct);
        var (retrying, _) = await PlayerAsync(factory, Name());
        var retried = await BuyAsync(retrying, count: 2, key: key);

        Assert.Equal(committed.Value, retried);
        Assert.Equal(50, (await retrying.GetCollectionAsync(Ct)).Gems);
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger WHERE reason = 'pack_buy'"));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM account_requests WHERE kind = 'pack_buy'"));
    }

    [Fact]
    public async Task Buy_key_reused_for_open_is_refused()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 250);
        var key = Guid.NewGuid();
        await BuyAsync(client, key: key);

        var error = await RefusedAsync(() => OpenAsync(client, key: key));

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RequestKeyReused), (error.StatusCode, error.ErrorCode));
        Assert.Equal(0L, await CountAsync(factory, "SELECT count(*) FROM pack_openings"));
        Assert.Equal([new OwnedPackDto(StarterPack, 1)], (await client.GetCollectionAsync(Ct)).OwnedPacks);
    }

    [Fact]
    public async Task Buy_refusals_write_nothing()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 250);
        await AddPackAsync(factory, CommonsOnly("old") with { Retired = true });

        var poor = await RefusedAsync(() => BuyAsync(client, count: 3));        // 300 > 250
        var none = await RefusedAsync(() => BuyAsync(client, count: 0));
        var many = await RefusedAsync(() => BuyAsync(client, count: 11));       // Cards:MaxPacksPerBuy is 10
        var unknown = await RefusedAsync(() => BuyAsync(client, "nope"));
        var retired = await RefusedAsync(() => BuyAsync(client, "old"));
        var keyless = await RefusedAsync(() => client.BuyPackAsync(StarterPack, Guid.Empty, 1, Ct));

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.InsufficientCurrency), (poor.StatusCode, poor.ErrorCode));
        Assert.All([none, many], e => Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.CardRuleInvalid), (e.StatusCode, e.ErrorCode)));
        Assert.All([unknown, retired], e => Assert.Equal((HttpStatusCode.NotFound, ApiErrors.PackUnavailable), (e.StatusCode, e.ErrorCode)));
        Assert.Equal(HttpStatusCode.BadRequest, keyless.StatusCode);
        var collection = await client.GetCollectionAsync(Ct);
        Assert.Equal(250, collection.Gems);
        Assert.Empty(collection.OwnedPacks);
        Assert.Equal(0L, await CountAsync(factory,
            "SELECT (SELECT count(*) FROM pack_ledger) + (SELECT count(*) FROM pack_inventory) + (SELECT count(*) FROM account_requests)" +
            " + (SELECT count(*) FROM wallet_ledger)"));
    }

    [Fact]
    public async Task Open_without_owned_pack_is_refused()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 1000);   // gems alone no longer open a pack

        var error = await RefusedAsync(() => OpenAsync(client));
        var unknown = await RefusedAsync(() => OpenAsync(client, "nope"));

        Assert.All([error, unknown], e => Assert.Equal((HttpStatusCode.Conflict, ApiErrors.NoPackOwned), (e.StatusCode, e.ErrorCode)));
        Assert.Equal(1000, (await client.GetCollectionAsync(Ct)).Gems);
        Assert.Equal(0L, await CountAsync(factory,
            "SELECT (SELECT count(*) FROM pack_openings) + (SELECT count(*) FROM pack_pity) + (SELECT count(*) FROM account_requests)"));
        var metrics = await factory.CreateClient().GetStringAsync("/metrics", Ct);
        Assert.Contains(metrics.Split('\n'), line => line.StartsWith("rpg_card_actions_refused_total{") && line.Contains("reason=\"NoPackOwned\""));
    }

    [Fact]
    public async Task Undrawable_owned_pack_stays_owned()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 100);
        await AddPackAsync(factory, Pack("epics", 10, 5, new Dictionary<string, int> { [CardRarities.Epic] = 10_000 }));
        await BuyAsync(client, "epics");
        await SeedAsync(factory, new CardCatalogFile("fixture-3", [.. Catalog().Cards.Where(c => c.Id != "item.e1")]));   // no epic left

        var error = await RefusedAsync(() => OpenAsync(client, "epics"));

        Assert.Equal((HttpStatusCode.NotFound, ApiErrors.PackUnavailable), (error.StatusCode, error.ErrorCode));
        Assert.Equal([new OwnedPackDto("epics", 1)], (await client.GetCollectionAsync(Ct)).OwnedPacks);
        Assert.Equal(0L, await CountAsync(factory, "SELECT count(*) FROM pack_ledger WHERE reason = 'open'"));
        // Review fix: an undrawable pack is not sold either, so nobody pays for packs that cannot open.
        var buy = await RefusedAsync(() => BuyAsync(client, "epics"));
        Assert.Equal((HttpStatusCode.NotFound, ApiErrors.PackUnavailable), (buy.StatusCode, buy.ErrorCode));
        Assert.Equal(90, (await client.GetCollectionAsync(Ct)).Gems);
    }

    /// <summary>
    /// Spec read-optimization RS20: the menu's count is the collection's, over no packs, several types, a zero row, a held refund
    /// and a retired type; another player's packs never count.
    /// </summary>
    [Fact]
    public async Task UnopenedCount_EqualsTheCollections()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var (client, player) = await PlayerAsync(factory, Name());
        var (_, other) = await PlayerAsync(factory, Name() + "-other");
        var commons = new Dictionary<string, int> { [CardRarities.Common] = 10_000 };
        foreach (var id in new[] { "retired", "held", "empty" })
        {
            await AddPackAsync(factory, Pack(id, 10, 5, commons));
        }

        async Task<int> CountedAsync()
        {
            var count = (await client.GetUnopenedPacksAsync(Ct)).Count;
            Assert.Equal((await client.GetCollectionAsync(Ct)).OwnedPacks.Where(p => p.RefundHeld != true).Sum(p => p.Count), count);
            return count;
        }

        Assert.Equal(0, await CountedAsync());   // an account Economy has never seen

        await GrantAsync(factory, player);
        await GrantAsync(factory, other);
        await factory.ExecuteAsync(
            "INSERT INTO pack_inventory (player_id, pack_id, count, updated_at, refund_held_version) VALUES " +
            $"('{player}', '{StarterPack}', 4, now(), NULL), ('{player}', 'retired', 2, now(), NULL), ('{player}', 'empty', 0, now(), NULL), " +
            $"('{player}', 'held', 7, now(), 2), ('{other}', '{StarterPack}', 50, now(), NULL)");

        Assert.Equal(13, await CountedAsync());   // version 2 of "held" is not published yet: no hold in force
        await admin.PutPackTypeAsync(Pack("retired", 10, 5, commons, retired: true), Ct);
        await admin.PutPackTypeAsync(Pack("held", 10, 5, commons, retired: true) with { RefundUnopened = true }, Ct);   // v2
        Assert.Equal(6, await CountedAsync());
        await admin.PutPackTypeAsync(Pack("held", 10, 5, commons), Ct);   // v3: on sale again, the hold ends with no player row written
        Assert.Equal(13, await CountedAsync());

        var anonymous = await RefusedAsync(() => new GameServerClient(factory.CreateClient()).GetUnopenedPacksAsync(Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    /// <summary>Spec read-optimization RS22: the pity question's index, in place of the one by date no query used.</summary>
    [Fact]
    public async Task PackOpenings_AreIndexedByPlayerAndPack()
    {
        await using var factory = await FactoryAsync();

        Assert.Equal("CREATE INDEX pack_openings_player_pack ON public.pack_openings USING btree (player_id, pack_id)",
            await factory.ScalarAsync<string>("SELECT string_agg(indexdef, ';') FROM pg_indexes WHERE tablename = 'pack_openings' AND indexname <> 'pack_openings_pkey'"));
    }

    [Fact]
    public async Task Buys_MoveTheBoughtCounter_AndTheUnopenedCount()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 500);

        await BuyAsync(client, count: 3);
        await BuyAsync(client, count: 1);
        await OpenAsync(client);

        Assert.Equal(3, (await client.GetUnopenedPacksAsync(Ct)).Count);
        var metrics = await factory.CreateClient().GetStringAsync("/metrics", Ct);
        Assert.DoesNotContain("rpg_packs_owned", metrics);   // spec read-optimization RS21: no count over every player
        Assert.DoesNotContain("rpg_cards_owned", metrics);
        Assert.Equal("4", Series(metrics, "rpg_packs_bought_total", $"pack=\"{StarterPack}\""));
        Assert.Equal("2", Series(metrics, "rpg_account_action_duration_seconds_count", "action=\"buy_pack\""));
    }

    /// <summary>The value of the series <paramref name="name"/> carrying every one of <paramref name="labels"/>, or null.</summary>
    private static string? Series(string metrics, string name, params string[] labels) =>
        metrics.Split('\n')
            .Where(line => (line.StartsWith(name + "{", StringComparison.Ordinal) || line.StartsWith(name + " ", StringComparison.Ordinal))
                           && labels.All(line.Contains))
            .Select(line => line[(Math.Max(line.LastIndexOf('}'), name.Length - 1) + 1)..].Trim().Split(' ')[0])
            .FirstOrDefault();

    // ---- retiring with a refund (spec pack-shop 2.5) -----------------------------------------------------------------

    /// <summary>The Open packs page opening: the one call that settles the player's refunds (spec pack-shop 2.5).</summary>
    private static Task<PackRefundsResponse> OpenPacksPageAsync(GameServerClient client) => client.RefundPacksAsync(Ct);

    private static Task<long> RefundRowsAsync(EconomyFactory factory) =>
        CountAsync(factory, "SELECT count(*) FROM pack_ledger WHERE reason = 'refund'");

    [Fact]
    public async Task RetireWithRefund_PaysEachOwnerWhatTheyPaid_OnTheOpenPacksPage()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var (alice, a) = await PlayerAsync(factory, Name() + "a");
        var (bob, b) = await PlayerAsync(factory, Name() + "b");
        await GrantAsync(factory, a, gems: 200);
        await GrantAsync(factory, b, gems: 100);
        var commons = new Dictionary<string, int> { [CardRarities.Common] = 10_000 };
        await AddPackAsync(factory, Pack("old", 10, 5, commons));
        await BuyAsync(alice, "old", 3);                                   // 3 at 10
        await AddPackAsync(factory, Pack("old", 30, 5, commons));          // version 2: 30 gems
        await BuyAsync(alice, "old", 2);                                   // 2 at 30: alice paid 90, has 110 left
        await BuyAsync(bob, "old", 1);                                     // 1 at 30: bob has 70 left
        await OpenAsync(alice, "old");                                     // opens spend the oldest first: 4 left = 2 at 30 + 2 at 10

        // The refund version may break the openability rule (a set with no cards): nobody opens it.
        var retired = await admin.PutPackTypeAsync(Pack("old", 30, 5, commons, set: "no-such-set", retired: true) with { RefundUnopened = true }, Ct);
        var pending = await RefusedAsync(() => OpenAsync(alice, "old"));   // not paid yet, and not opened
        await PlayerAsync(factory, Name() + "a");                          // a login pays nothing
        var read = await bob.GetCollectionAsync(Ct);                       // nor does the collection read
        var before = await RefundRowsAsync(factory);
        var aliceRefunds = await OpenPacksPageAsync(alice);                // the Open packs page pays, and says what it paid
        var bobRefunds = await OpenPacksPageAsync(bob);
        var aliceAgain = await OpenPacksPageAsync(alice);                  // a second visit finds nothing due
        var bobNow = await bob.GetCollectionAsync(Ct);
        var aliceNow = await alice.GetCollectionAsync(Ct);

        Assert.True(retired.RefundUnopened);
        Assert.Equal((HttpStatusCode.NotFound, ApiErrors.PackUnavailable), (pending.StatusCode, pending.ErrorCode));
        Assert.Contains("Open packs page", pending.Problem?.Detail);
        Assert.Equal(0L, before);
        Assert.Equal([new OwnedPackDto("old", 1)], read.OwnedPacks);
        Assert.Equal([new PackRefundDto("old", 4, 80)], aliceRefunds.Refunded);
        Assert.Equal([new PackRefundDto("old", 1, 30)], bobRefunds.Refunded);
        Assert.Empty(aliceAgain.Refunded);
        Assert.Equal((190L, 100L), (aliceNow.Gems, bobNow.Gems));          // 110 + 80, 70 + 30
        Assert.Empty(aliceNow.OwnedPacks);
        Assert.Empty(bobNow.OwnedPacks);
        Assert.Equal(2L, await CountAsync(factory, "SELECT count(*) FROM pack_ledger WHERE reason = 'refund' AND pack_version = 3"));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger WHERE reason = 'pack_refund' AND delta = 80"));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger WHERE reason = 'pack_refund' AND delta = 30"));
        await AssertPackLedgerAsync(factory);
        var metrics = await factory.CreateClient().GetStringAsync("/metrics", Ct);
        Assert.Equal("5", Series(metrics, "rpg_packs_refunded_total", "pack=\"old\""));
        Assert.Equal("110", Series(metrics, "rpg_pack_refund_gems_total"));
    }

    /// <summary>Postgres is a hard dependency (the user): with it down, the login's account session answers 503 (spec
    /// player-auth: the sign-in itself is Keycloak's, so the first game call is where this shows).</summary>
    [Fact]
    public async Task Login_WithPostgresUnreachable_Is503()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack, database: StackFixture.Unreachable.Postgres);
        var (client, _) = await PlayerAsync(factory, Name());

        var error = await RefusedAsync(() => client.StartAccountSessionAsync(Ct));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
    }

    /// <summary>
    /// Security review fix: the refund's ledger key is derived from public values, so a player could buy with that very key.
    /// Refund rows have a key space of their own (the reason is part of the unique key), and an owner that still fails never
    /// stops the pass for everyone else.
    /// </summary>
    [Fact]
    public async Task Refund_APlayersOwnKeyCannotBlockIt()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var (mallory, m) = await PlayerAsync(factory, Name() + "m");
        var (other, o) = await PlayerAsync(factory, Name() + "o");
        await GrantAsync(factory, m, gems: 100);
        await GrantAsync(factory, o, gems: 100);
        var commons = new Dictionary<string, int> { [CardRarities.Common] = 10_000 };
        await AddPackAsync(factory, Pack("old", 10, 5, commons));
        await BuyAsync(mallory, "old", 1, CardStore.RefundKey(m, "old", 2, 0));   // the key the refund will use
        await BuyAsync(other, "old", 1);
        await admin.PutPackTypeAsync(Pack("old", 10, 5, commons, retired: true) with { RefundUnopened = true }, Ct);   // version 2

        var paid = await OpenPacksPageAsync(mallory);
        await OpenPacksPageAsync(other);

        Assert.Equal([new PackRefundDto("old", 1, 10)], paid.Refunded);
        Assert.Equal(2L, await RefundRowsAsync(factory));
        Assert.Equal((100L, 100L), ((await mallory.GetCollectionAsync(Ct)).Gems, (await other.GetCollectionAsync(Ct)).Gems));
        await AssertPackLedgerAsync(factory);
    }

    /// <summary>
    /// Spec pack-shop 2.5: packs no buy row prices (a damaged ledger) are never refunded for nothing nor taken away. What the
    /// buys prove is paid, the rest stays in the inventory held for a support check: the collection flags it, the open says so,
    /// later visits leave it alone, and the failure metric moves.
    /// </summary>
    [Fact]
    public async Task Refund_UnpricedPacks_AreHeldForASupportCheck_AndThePricedOnesPaid()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 100);
        var commons = new Dictionary<string, int> { [CardRarities.Common] = 10_000 };
        await AddPackAsync(factory, Pack("old", 10, 5, commons));
        await BuyAsync(client, "old", 3);
        await factory.ExecuteAsync($"UPDATE pack_ledger SET delta = 1 WHERE player_id = '{player}' AND reason = 'buy'");   // the ledger now prices 1 of 3

        await admin.PutPackTypeAsync(Pack("old", 10, 5, commons, retired: true) with { RefundUnopened = true }, Ct);
        var first = await OpenPacksPageAsync(client);
        var second = await OpenPacksPageAsync(client);   // a later visit leaves the held packs alone
        var collection = await client.GetCollectionAsync(Ct);
        var open = await RefusedAsync(() => OpenAsync(client, "old"));

        Assert.Equal([new PackRefundDto("old", 1, 10)], first.Refunded);
        Assert.Empty(second.Refunded);
        Assert.Equal(80, collection.Gems);                                         // 70 after the buy + the one priced pack
        Assert.Equal([new OwnedPackDto("old", 2, RefundHeld: true)], collection.OwnedPacks);
        Assert.Equal(0, (await client.GetUnopenedPacksAsync(Ct)).Count);           // held packs cannot be opened: not counted
        Assert.Equal(ApiErrors.PackUnavailable, open.ErrorCode);
        Assert.Contains("support check", open.Problem?.Detail);
        Assert.Equal(1L, await RefundRowsAsync(factory));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger WHERE reason = 'pack_refund' AND delta = 10"));
        var metrics = await factory.CreateClient().GetStringAsync("/metrics", Ct);
        Assert.Equal("1", Series(metrics, "rpg_pack_refund_failures_total", "pack=\"old\"", "reason=\"held\""));

        // Review fix: operations repairs the ledger and clears the hold; the next visit pays the rest, once, without paying the
        // already refunded pack again (it gets keys of its own).
        await factory.ExecuteAsync($"UPDATE pack_ledger SET delta = 3 WHERE player_id = '{player}' AND reason = 'buy';" +
                                   $"UPDATE pack_inventory SET refund_held_version = NULL WHERE player_id = '{player}'");

        var settled = await OpenPacksPageAsync(client);
        await OpenPacksPageAsync(client);
        var after = await client.GetCollectionAsync(Ct);

        Assert.Equal([new PackRefundDto("old", 2, 20)], settled.Refunded);
        Assert.Equal(100, after.Gems);                                             // 80 + the two packs at 10
        Assert.Empty(after.OwnedPacks);
        Assert.Equal(2L, await RefundRowsAsync(factory));
        await AssertPackLedgerAsync(factory);
    }

    /// <summary>
    /// Review fix: the ledger is replayed in order (buys join a queue, opens take the oldest, refunds take what they paid), so a
    /// type refunded, put back on sale at another price, bought again and refunded again pays what the new packs cost; and a
    /// hold from the first retirement does not follow the packs into the next one.
    /// </summary>
    [Fact]
    public async Task Refund_AfterAnUnretireAndANewBuy_PaysTheNewPrice_AndAnOldHoldDoesNotStick()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 1000);
        var commons = new Dictionary<string, int> { [CardRarities.Common] = 10_000 };
        await AddPackAsync(factory, Pack("old", 100, 5, commons));
        await BuyAsync(client, "old", 3);                                                                  // 3 at 100: 700 left
        await admin.PutPackTypeAsync(Pack("old", 100, 5, commons, retired: true) with { RefundUnopened = true }, Ct);   // v2
        var first = await OpenPacksPageAsync(client);                                                      // +300: 1000
        await admin.PutPackTypeAsync(Pack("old", 200, 5, commons), Ct);                                   // v3: back on sale at 200
        await BuyAsync(client, "old", 2);                                                                  // 2 at 200: 600 left
        await OpenAsync(client, "old");                                                                    // 1 left, at 200
        await factory.ExecuteAsync($"UPDATE pack_inventory SET refund_held_version = 2 WHERE player_id = '{player}'");   // an old hold, for v2

        var onSale = await client.GetCollectionAsync(Ct);
        var countOnSale = (await client.GetUnopenedPacksAsync(Ct)).Count;
        await admin.PutPackTypeAsync(Pack("old", 200, 5, commons, retired: true) with { RefundUnopened = true }, Ct);   // v4
        var second = await OpenPacksPageAsync(client);

        Assert.Equal([new PackRefundDto("old", 3, 300)], first.Refunded);
        Assert.Equal([new OwnedPackDto("old", 1)], onSale.OwnedPacks);                                     // not shown as held
        Assert.Equal(1, countOnSale);                                                                      // and counted
        Assert.Equal([new PackRefundDto("old", 1, 200)], second.Refunded);                                 // the 200 it cost
        Assert.Equal(800, (await client.GetCollectionAsync(Ct)).Gems);
        await AssertPackLedgerAsync(factory);
    }

    /// <summary>Review fix: a committed buy is still answered by its key after Cards:MaxPacksPerBuy is lowered (acceptance 2).</summary>
    [Fact]
    public async Task Buy_Replayed_AfterTheLimitIsLowered_ReturnsTheStoredResponse()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 2000);
        var store = factory.Services.GetRequiredService<CardStore>();
        var key = Guid.NewGuid();

        var committed = await store.BuyPacksAsync(player, Name(), StarterPack, 10, 10, key, await FenceOfAsync(client),
            DateTimeOffset.UtcNow, Ct);
        var replayed = await store.BuyPacksAsync(player, Name(), StarterPack, 10, 5, key, await FenceOfAsync(client),
            DateTimeOffset.UtcNow, Ct);
        var fresh = await store.BuyPacksAsync(player, Name(), StarterPack, 10, 5, Guid.NewGuid(), await FenceOfAsync(client),
            DateTimeOffset.UtcNow, Ct);

        Assert.True(replayed.Replayed);
        Assert.Equal(committed.Value, replayed.Value);
        Assert.Equal(CardFailure.RuleInvalid, fresh.Problem?.Failure);   // a new buy of 10 is over the lowered limit
    }

    [Fact]
    public async Task Refund_SkipsATypeUnretiredBeforeThePlayerVisits()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 100);
        var commons = new Dictionary<string, int> { [CardRarities.Common] = 10_000 };
        await AddPackAsync(factory, Pack("old", 10, 5, commons));
        await BuyAsync(client, "old", 2);
        await admin.PutPackTypeAsync(Pack("old", 10, 5, commons, retired: true) with { RefundUnopened = true }, Ct);
        await admin.PutPackTypeAsync(Pack("old", 10, 5, commons), Ct);   // changed their mind in the same maintenance window

        var visit = await OpenPacksPageAsync(client);
        var opened = await OpenAsync(client, "old");

        Assert.Empty(visit.Refunded);

        Assert.Equal((3, 1), (opened.PackVersion, opened.PacksLeft));   // v1, the refund retirement, then v3 back on sale
        Assert.Equal(80, (await client.GetCollectionAsync(Ct)).Gems);
        Assert.Equal(0L, await RefundRowsAsync(factory));
    }

    [Fact]
    public async Task RetireWithRefund_ARefundNeedsARetiredVersion()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var commons = new Dictionary<string, int> { [CardRarities.Common] = 10_000 };

        var error = await RefusedAsync(() => admin.PutPackTypeAsync(Pack("p", 10, 5, commons) with { RefundUnopened = true }, Ct));
        var listed = await admin.PutPackTypeAsync(Pack("p", 10, 5, commons), Ct);

        Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.CardRuleInvalid), (error.StatusCode, error.ErrorCode));
        Assert.Null(listed.RefundUnopened);   // left off the JSON unless true
        // A pack type saved before the 5-card rule can still be retired, or refunded, at its own size, within the old 1-20 bound.
        var oldSize = await admin.PutPackTypeAsync(Pack("p", 10, 3, commons, retired: true) with { RefundUnopened = true }, Ct);
        Assert.Equal(3, oldSize.CardCount);
        foreach (var size in new[] { 0, -1, 21 })
        {
            var bad = await RefusedAsync(() => admin.PutPackTypeAsync(Pack("p", 10, size, commons, retired: true), Ct));
            Assert.Equal(ApiErrors.CardRuleInvalid, bad.ErrorCode);
        }
    }

    // ---- dust and the run lock ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Dust_ACoreCard_AnUnknownCard_AndACardNotHeld_AreRefused()
    {
        await using var factory = await FactoryAsync();
        var (client, _) = await PlayerAsync(factory, Name());

        var core = await RefusedAsync(() => client.DustCardAsync("item.core1", Guid.NewGuid(), Ct));
        var unknown = await RefusedAsync(() => client.DustCardAsync("item.nope", Guid.NewGuid(), Ct));
        var notHeld = await RefusedAsync(() => client.DustCardAsync("item.e1", Guid.NewGuid(), Ct));

        Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.CardNotCollectible), (core.StatusCode, core.ErrorCode));
        Assert.Equal(ApiErrors.CardNotCollectible, unknown.ErrorCode);
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.CardNotOwned), (notHeld.StatusCode, notHeld.ErrorCode));
    }

    [Fact]
    public async Task Dust_ACardOwnedWhenTheRunStarted_IsLockedUntilTheRunEnds()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));
        var run = await factory.StartRunAsync(client, player, "hero.a");
        var runId = run.RunId.ToString("D");

        var locked = await RefusedAsync(() => client.DustCardAsync("item.k1", Guid.NewGuid(), Ct));
        var collection = await client.GetCollectionAsync(Ct);

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.CardLockedByRun), (locked.StatusCode, locked.ErrorCode));
        Assert.Equal((runId, "Active"), (locked.Problem!.RunId, locked.Problem.RunStatus));
        Assert.Equal((runId, "Active"), (collection.ActiveRunId, collection.ActiveRunStatus));
        Assert.Equal(runId, collection.Owned.Single().LockedByRunId);
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM card_holdings"));
    }

    [Fact]
    public async Task Dust_ACardAcquiredAfterTheRunStarted_IsNotLocked()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await factory.StartRunAsync(client, player, "hero.a");
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(1));

        var dusted = await client.DustCardAsync("item.k1", Guid.NewGuid(), Ct);

        Assert.Equal(5, dusted.DustGained);
    }

    /// <summary>The abandon is Runs' (the fence, then the run's RunEnded): Economy releases the lock and reports no run held.</summary>
    [Fact]
    public async Task Dust_AfterTheRunIsAbandoned_Succeeds()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));
        var run = await factory.StartRunAsync(client, player, "hero.a");
        await RefusedAsync(() => client.DustCardAsync("item.k1", Guid.NewGuid(), Ct));

        await factory.AbandonRunAsync(client, player, run.RunId);
        var dusted = await client.DustCardAsync("item.k1", Guid.NewGuid(), Ct);

        Assert.Equal(5, dusted.DustGained);
        // Runs' run status and current run, as Economy sees them: the run's lock ended, no run reported for the account.
        Assert.True(await factory.ScalarAsync<bool>("SELECT ended_at IS NOT NULL FROM run_locks WHERE run_id = $1", run.RunId));
        Assert.Null((await client.GetCollectionAsync(Ct)).ActiveRunId);
    }

    /// <summary>
    /// Spec economy-split 7 ("The run status Economy reports"): a Verifying run is a lock still open, reported Active, until the
    /// run's RunEnded (its verdict). That it cannot be abandoned (409 1410) is Runs' rule and stays in the API suite.
    /// </summary>
    [Fact]
    public async Task Dust_AVerifyingRunKeepsTheLock_UntilTheVerdict_AndCannotBeAbandoned()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));
        var run = await factory.StartRunAsync(client, player, "hero.a");   // Runs then sets the run Verifying: no fact, the lock stays

        var locked = await RefusedAsync(() => client.DustCardAsync("item.k1", Guid.NewGuid(), Ct));
        await factory.EndRunAsync(player, run.RunId, RunStatus.Won);       // the verdict: the run's RunEnded
        var freed = await client.DustCardAsync("item.k1", Guid.NewGuid(), Ct);

        Assert.Equal((ApiErrors.CardLockedByRun, "Active"), (locked.ErrorCode, locked.Problem!.RunStatus));
        Assert.Equal(5, freed.DustGained);
    }

    [Fact]
    public async Task RunStart_ConcurrentWithDust_PoolMatchesTheHoldings()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));

        var start = factory.StartRunAsync(client, player, "hero.a");
        var dust = Task.Run(async () =>
        {
            try
            {
                await client.DustCardAsync("item.k1", Guid.NewGuid(), Ct);
                return true;
            }
            catch (GameServerApiException)
            {
                return false;
            }
        }, Ct);
        var run = await start;
        var dusted = await dust;

        // Either the dust won (the card is gone and not in the pool) or the run did (the card is in the pool and locked).
        var pool = run.CardPool!;
        Assert.Equal(!dusted, pool.Contains("item.k1"));
        Assert.Equal(!dusted, (await client.GetCollectionAsync(Ct)).Owned.Any(o => o.CardId == "item.k1"));
    }

    /// <summary>
    /// Spec pack-shop: owned packs of a retired type open with its latest version, so a retirement is checked like any other
    /// version: one that could not be drawn, or that can give a rarity with no card rate, is refused when it is saved, and the
    /// packs players own keep opening with the last good version.
    /// </summary>
    [Fact]
    public async Task Admin_ARetirementThatWouldTrapOwnedPacks_IsRefused()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 100);
        var commons = new Dictionary<string, int> { [CardRarities.Common] = 10_000 };
        await AddPackAsync(factory, Pack("old", 10, 5, commons));
        await BuyAsync(client, "old", 2);
        await factory.ExecuteAsync("DELETE FROM card_rates WHERE rarity = 'epic'");

        var undrawable = await RefusedAsync(() => admin.PutPackTypeAsync(
            Pack("old", 10, 5, new Dictionary<string, int> { [CardRarities.Common] = 10_000 }, set: "no-such-set", retired: true), Ct));
        var unrated = await RefusedAsync(() => admin.PutPackTypeAsync(
            Pack("old", 10, 5, new Dictionary<string, int> { [CardRarities.Common] = 5_000, [CardRarities.Epic] = 5_000 }, retired: true), Ct));
        var opened = await OpenAsync(client, "old");

        Assert.All([undrawable, unrated], e => Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.CardRuleInvalid), (e.StatusCode, e.ErrorCode)));
        Assert.Contains("no card rate", unrated.Problem?.Detail);
        Assert.Equal((1, 1), (opened.PackVersion, opened.PacksLeft));   // still the last good version
        await admin.PutPackTypeAsync(Pack("old", 10, 5, commons, retired: true), Ct);   // a sound retirement is fine
        Assert.Equal(2, (await OpenAsync(client, "old")).PackVersion);
    }

    /// <summary>
    /// Spec pack-shop: a rarity only a pity timer (or a first-pack guarantee) can give still needs a card rate: refused at the
    /// save, and when the rate goes away later the pack is no longer sold and an owned one is refused without being spent.
    /// </summary>
    [Fact]
    public async Task APityOnlyRarity_NeedsACardRate_AtTheSaveTheBuyAndTheOpen()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 100);
        var commons = new Dictionary<string, int> { [CardRarities.Common] = 10_000 };
        await AddPackAsync(factory, Pack("pity", 10, 5, commons, pity: new Dictionary<string, int> { [CardRarities.Mythic] = 2 }));
        await BuyAsync(client, "pity");
        await factory.ExecuteAsync("DELETE FROM card_rates WHERE rarity = 'mythic'");

        var save = await RefusedAsync(() => admin.PutPackTypeAsync(Pack("pity2", 10, 5, commons,
            first: new Dictionary<string, int> { [CardRarities.Mythic] = 1 }, pity: new Dictionary<string, int> { [CardRarities.Mythic] = 2 }), Ct));
        var buy = await RefusedAsync(() => BuyAsync(client, "pity"));
        var open = await RefusedAsync(() => OpenAsync(client, "pity"));

        Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.CardRuleInvalid), (save.StatusCode, save.ErrorCode));
        Assert.All([buy, open], e => Assert.Equal((HttpStatusCode.NotFound, ApiErrors.PackUnavailable), (e.StatusCode, e.ErrorCode)));
        var collection = await client.GetCollectionAsync(Ct);
        Assert.Equal(90, collection.Gems);
        Assert.Equal([new OwnedPackDto("pity", 1)], collection.OwnedPacks);   // kept, to open once the rate is back
    }

    [Fact]
    public async Task Admin_APackNobodyCanDrawFrom_IsRefused_AndOneThatBecomesUndrawableIsUnavailable()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 100);
        // Only legendary odds, and the only legendaries are core-free items in the descent set: drawable. Epic-only is too.
        await AddPackAsync(factory, Pack("epics", 10, 5, new Dictionary<string, int> { [CardRarities.Epic] = 10_000 }));
        await BuyAsync(client, "epics");
        // Retire every epic: the pack is now undrawable, and the open must say so without spending the pack.
        await SeedAsync(factory, new CardCatalogFile("fixture-3", [.. Catalog().Cards.Where(c => c.Id != "item.e1")]));

        var error = await RefusedAsync(() => OpenAsync(client, "epics"));
        var refused = await RefusedAsync(() => admin.PutPackTypeAsync(Pack("epics2", 10, 5,
            new Dictionary<string, int> { [CardRarities.Epic] = 10_000 }), Ct));

        Assert.Equal((HttpStatusCode.NotFound, ApiErrors.PackUnavailable), (error.StatusCode, error.ErrorCode));
        Assert.Equal(ApiErrors.CardRuleInvalid, refused.ErrorCode);
        Assert.Equal(90, (await client.GetCollectionAsync(Ct)).Gems);
    }

    [Fact]
    public async Task Seeder_RefusesAnItemThatIsMythic_AndACharacterThatIsNot()
    {
        await using var factory = await FactoryAsync();
        var store = factory.Services.GetRequiredService<CardStore>();
        var mythicItem = new CardCatalogFile("bad-1", [new CatalogFileCard("item.x", "item", "mythic", "core", true, [])]);
        var plainHero = new CardCatalogFile("bad-2", [new CatalogFileCard("hero.x", "character", "legendary", "core", true, [])]);

        await Assert.ThrowsAsync<ArgumentException>(() => store.SeedCatalogAsync(mythicItem, DateTimeOffset.UtcNow, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SeedCatalogAsync(plainHero, DateTimeOffset.UtcNow, Ct));
    }

    [Fact]
    public async Task SeedEconomy_RunTwice_SeedsOnce_AndNeverOverwritesAnAdminsVersion()
    {
        await using var factory = await FactoryAsync();   // seeds once already
        var (admin, _) = await PlayerAsync(factory, "designer");
        await admin.PutCardRateAsync(new CardRateRequest(CardRarities.Epic, 130, 520), Ct);
        var store = factory.Services.GetRequiredService<CardStore>();

        var again = await store.SeedEconomyAsync(CardFixtures.Economy(), 100_000, 100_000, DateTimeOffset.UtcNow, Ct);

        Assert.Equal((0, 0, 0), again);
        Assert.Equal(2, (await admin.ListCardRatesAsync(Ct)).Rates.Single(r => r.Rarity == CardRarities.Epic).Version);
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM pack_types WHERE pack_id = 'descent-pack'"));
    }

    [Fact]
    public async Task TheShippedSeedFile_IsValid_AndSeedsItsPackOverTheFixtureCatalog()
    {
        // infra/economy/card_economy.json is what a fresh server seeds (Cards:SeedFile): it must parse, pass every rule and give a
        // drawable pack. Run over the fixture catalog (same set and rarities), not the demo's content.
        var path = Path.Combine(CopyTests.RepoRoot(), "infra", "economy", "card_economy.json");   // any output folder (bin/alt too)
        var seed = System.Text.Json.JsonSerializer.Deserialize<CardEconomySeed>(await File.ReadAllTextAsync(path, Ct),
            Rpg.Contracts.Serialization.RpgJson.Options)!;
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await factory.MigrateAsync();
        var store = factory.Services.GetRequiredService<CardStore>();
        await store.SeedCatalogAsync(CatalogWithBloodMoon(), DateTimeOffset.UtcNow, Ct);

        var (rates, packs, skipped) = await store.SeedEconomyAsync(seed, 100_000, 100_000, DateTimeOffset.UtcNow, Ct);

        // Spec second-pack 2.6: the Descent and the Blood Moon pack, both drawable over a catalog with both sets.
        Assert.Equal((5, 2, 0), (rates, packs, skipped));
        Assert.Equal(CardRarities.Order.Length, seed.Rates.Count);
        Assert.Equal(["descent-pack", BloodMoonPack], seed.Packs.Select(p => p.PackId).ToArray());
        foreach (var pack in seed.Packs)
        {
            Assert.Equal((10, 20, 30), (pack.PityPacks[CardRarities.Epic], pack.PityPacks[CardRarities.Legendary], pack.PityPacks[CardRarities.Mythic]));
            Assert.Equal((5, 10, 15), (pack.FirstGuarantees[CardRarities.Epic], pack.FirstGuarantees[CardRarities.Legendary], pack.FirstGuarantees[CardRarities.Mythic]));
            Assert.Equal(CardRarities.Rare, pack.MinRarityPerPack);
        }
        Assert.Equal([BloodMoon], seed.Packs[1].SetIds);
    }

    [Fact]
    public async Task SeedEconomy_ASecondPackType_WaitsForItsSet_ThenSeedsOnce()
    {
        // Spec second-pack 4 and 6: a seed with the Blood Moon pack over a catalog that has no Blood Moon cards yet seeds the
        // Descent pack and skips Blood Moon (its set check refuses a set with no cards; nothing half-written); once the set is
        // in the catalog it seeds, and a further seeding changes nothing.
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await factory.MigrateAsync();
        var store = factory.Services.GetRequiredService<CardStore>();
        var seed = CardFixtures.Economy() with { Packs = [.. CardFixtures.Economy().Packs, BloodMoonPackType()] };
        await store.SeedCatalogAsync(Catalog(), DateTimeOffset.UtcNow, Ct);

        Assert.Equal((5, 1, 1), await store.SeedEconomyAsync(seed, 100_000, 100_000, DateTimeOffset.UtcNow, Ct));
        Assert.Equal(0L, await CountAsync(factory, $"SELECT count(*) FROM pack_types WHERE pack_id = '{BloodMoonPack}'"));

        await store.SeedCatalogAsync(CatalogWithBloodMoon(), DateTimeOffset.UtcNow, Ct);   // the next deploy brings the whole set

        Assert.Equal(6L, await CountAsync(factory, $"SELECT count(*) FROM cards WHERE set_id = '{BloodMoon}' AND NOT retired"));
        Assert.Equal((0, 1, 0), await store.SeedEconomyAsync(seed, 100_000, 100_000, DateTimeOffset.UtcNow, Ct));
        Assert.Equal((0, 0, 0), await store.SeedEconomyAsync(seed, 100_000, 100_000, DateTimeOffset.UtcNow, Ct));
        Assert.Equal(1L, await CountAsync(factory, $"SELECT count(*) FROM pack_types WHERE pack_id = '{BloodMoonPack}'"));
        Assert.Equal(1L, await CountAsync(factory, $"SELECT count(*) FROM pack_types WHERE pack_id = '{StarterPack}'"));
    }

    [Fact]
    public async Task Seeder_FourNewDescentCards_AddsTheRowsOnce_AndTheDescentPackStaysOpenable()
    {
        // Spec descent-lifebinder 6: a deploy adds a Mythic character and a Common, an Epic and a Legendary item to the
        // Descent set. The seeder adds the four rows as a new catalog version, a second seeding changes nothing, the pack type
        // is unchanged and still opens, and a new version of it still passes the openability rule.
        await using var factory = await FactoryAsync();
        var store = factory.Services.GetRequiredService<CardStore>();
        CatalogFileCard[] added =
        [
            new("hero.healer", CardKinds.Character, CardRarities.Mythic, Descent, false, []),
            new("item.healer.c", CardKinds.Item, CardRarities.Common, Descent, false, ["Pool.Treasure", "Pool.Shop", "Pool.Chest"]),
            new("item.healer.e", CardKinds.Item, CardRarities.Epic, Descent, false, ["Pool.Treasure"]),
            new("item.healer.l", CardKinds.Item, CardRarities.Legendary, Descent, false, ["Pool.Boss"]),
        ];
        var grown = new CardCatalogFile("fixture-healer", [.. Catalog().Cards, .. added]);
        var before = await CountAsync(factory, $"SELECT count(*) FROM cards WHERE set_id = '{Descent}' AND NOT retired");

        var first = await store.SeedCatalogAsync(grown, DateTimeOffset.UtcNow, Ct);
        var again = await store.SeedCatalogAsync(grown, DateTimeOffset.UtcNow, Ct);

        Assert.True(first.Changed);
        Assert.Equal((first.Version, false), again);
        Assert.Equal(before + 4, await CountAsync(factory, $"SELECT count(*) FROM cards WHERE set_id = '{Descent}' AND NOT retired"));
        Assert.Equal(4L, await CountAsync(factory,
            $"SELECT count(*) FROM cards WHERE card_id IN ('hero.healer', 'item.healer.c', 'item.healer.e', 'item.healer.l') AND set_id = '{Descent}' AND NOT retired"));
        Assert.Equal(2L, await CountAsync(factory, "SELECT count(*) FROM catalog_versions"));
        Assert.Equal(1L, await CountAsync(factory, $"SELECT count(*) FROM pack_types WHERE pack_id = '{StarterPack}'"));

        await factory.Services.GetRequiredService<CatalogCache>().InvalidateAsync(CatalogCache.CardsKey, CatalogCache.PacksKey);
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 1000);
        var opened = await BuyAndOpenAsync(client);
        Assert.Equal(5, opened.Cards.Count);
        Assert.Contains((await client.GetCardCatalogAsync(Ct)).Cards, c => c.Id == "hero.healer" && c.Rarity == CardRarities.Mythic);

        await AddPackAsync(factory, CardFixtures.Economy().Packs.Single(p => p.PackId == StarterPack) with { PriceGems = 120 });   // re-checked on save
        Assert.Equal(2L, await CountAsync(factory, $"SELECT count(*) FROM pack_types WHERE pack_id = '{StarterPack}'"));
    }

    private static string PityOf(CollectionResponse collection, string pack) =>
        string.Join(",", collection.Pity.Where(p => p.PackId == pack)
            .SelectMany(p => p.MissedPacks.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => $"{m.Key}={m.Value}")));

    /// <summary>A new player's collection: the counters of pack types nobody of theirs has opened.</summary>
    private static async Task<CollectionResponse> FreshPlayerCollectionAsync(EconomyFactory factory)
    {
        var (fresh, _) = await PlayerAsync(factory, "fresh" + Guid.NewGuid().ToString("N")[..12]);
        return await fresh.GetCollectionAsync(Ct);
    }

    [Fact]
    public async Task BloodMoonPack_DrawsOnlyItsSet_KeepsItsOwnPity_AndAReplayedOpenSpendsOnce()
    {
        // Spec second-pack 6 and acceptance scenario 1 for the second pack type.
        await using var factory = await FactoryAsync(catalog: CatalogWithBloodMoon());
        await AddPackAsync(factory, BloodMoonPackType());
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, gems: 100 * 14);
        await BuyAsync(client, BloodMoonPack, count: 10);
        await BuyAsync(client, StarterPack, count: 4);
        await OpenAsync(client, StarterPack);   // the Descent counters leave their first-open defaults
        await OpenAsync(client, StarterPack);
        var before = await client.GetCollectionAsync(Ct);
        var descentPityBefore = PityOf(before, StarterPack);
        // Blood Moon's own first-open countdowns are untouched by the Descent opens (pity and first guarantees per pack type).
        Assert.Equal(PityOf(await FreshPlayerCollectionAsync(factory), BloodMoonPack), PityOf(before, BloodMoonPack));
        var key = Guid.NewGuid();

        var first = await OpenAsync(client, BloodMoonPack, key);
        var again = await OpenAsync(client, BloodMoonPack, key);
        var opened = new List<PackOpenResponse> { first };
        for (var i = 0; i < 8; i++)
        {
            opened.Add(await OpenAsync(client, BloodMoonPack));
        }

        Assert.Equal(first.Cards, again.Cards);
        Assert.Equal(first, again with { Cards = first.Cards });
        var bloodMoonCards = CatalogWithBloodMoon().Cards.Where(c => c.SetId == BloodMoon).Select(c => c.Id).ToHashSet();
        Assert.All(opened.SelectMany(o => o.Cards), card => Assert.Contains(card.CardId, bloodMoonCards));
        // Its own first-pack guarantee: an Epic or better within the first 5 Blood Moon packs (Descent's opens never count).
        var better = new[] { CardRarities.Epic, CardRarities.Legendary, CardRarities.Mythic };
        Assert.Contains(opened.Take(5).SelectMany(o => o.Cards), card => better.Contains(card.Rarity));
        var collection = await client.GetCollectionAsync(Ct);
        Assert.Equal([new OwnedPackDto(BloodMoonPack, 1), new OwnedPackDto(StarterPack, 2)],
            collection.OwnedPacks.OrderBy(p => p.PackId, StringComparer.Ordinal));
        Assert.Equal(descentPityBefore, PityOf(collection, StarterPack));   // the Descent counters never moved
        Assert.Equal(9L, await CountAsync(factory, $"SELECT count(*) FROM pack_openings WHERE pack_id = '{BloodMoonPack}'"));
        await AssertPackLedgerAsync(factory);
        await AssertCardLedgerAsync(factory);
    }

    // ---- craft -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Craft_Refusals_NotEnoughDust_AlreadyOwned_Core_Unknown()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, dust: 50);
        await OwnAsync(factory, player, "item.k1");

        var poor = await RefusedAsync(() => client.CraftCardAsync("item.l1", Guid.NewGuid(), Ct));
        var owned = await RefusedAsync(() => client.CraftCardAsync("item.k1", Guid.NewGuid(), Ct));
        var core = await RefusedAsync(() => client.CraftCardAsync("item.core1", Guid.NewGuid(), Ct));
        var unknown = await RefusedAsync(() => client.CraftCardAsync("item.nope", Guid.NewGuid(), Ct));

        Assert.Equal(ApiErrors.InsufficientCurrency, poor.ErrorCode);
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.CardAlreadyOwned), (owned.StatusCode, owned.ErrorCode));
        Assert.Equal(ApiErrors.CardNotCollectible, core.ErrorCode);
        Assert.Equal(ApiErrors.CardNotCollectible, unknown.ErrorCode);
        Assert.Equal(50, (await client.GetCollectionAsync(Ct)).Dust);
    }

    [Fact]
    public async Task Craft_DuringARun_IsAllowed_AndTheNewCardIsNotInThatRunsPool()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await GrantAsync(factory, player, dust: 100);
        var run = await factory.StartRunAsync(client, player, "hero.a");

        await client.CraftCardAsync("item.r1", Guid.NewGuid(), Ct);

        Assert.DoesNotContain("item.r1", run.CardPool!);
        Assert.Null((await client.GetCollectionAsync(Ct)).Owned.Single().LockedByRunId);
    }

    // ---- the run's pool ----------------------------------------------------------------------------------------------

    /// <summary>
    /// The pool Economy computes and keeps with the run's lock. Storing it on the run row and resume returning it are Runs'; the
    /// Economy half of "returns it again" is a retried run-start call for the same run id, answered with the stored pool.
    /// </summary>
    [Fact]
    public async Task RunStart_ReturnsAndStoresThePool_CoreAndOwned_AndResumeReturnsItAgain()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await OwnAsync(factory, player, "item.e1");
        await OwnAsync(factory, player, "hero.m1");

        var run = await factory.StartRunAsync(client, player, "hero.a", "hero.m1");
        var resumed = await factory.StartRunAsync(player, run.RunId, await client.SessionAsync(Ct), "hero.a", "hero.m1");

        Assert.Equal(CoreItems.Append("item.e1").Order(StringComparer.Ordinal), run.CardPool!);
        Assert.Equal(run.CardPool!.Order(StringComparer.Ordinal), run.CardPool!);   // stored sorted, ordinally
        Assert.Equal([.. CoreCharacters, "hero.m1"], run.UnlockedCharacterIds!);
        Assert.Equal(run.CardPool, resumed.CardPool);
        Assert.Equal(run.UnlockedCharacterIds, resumed.UnlockedCharacterIds);
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM run_locks WHERE card_pool IS NOT NULL"));
    }

    /// <summary>The refused starts lock nothing: the earlier run's lock is the one still held (Runs creates no run on a 1409).</summary>
    [Fact]
    public async Task RunStart_ACharacterTheAccountDoesNotOwn_Is400_1409_AndNoRunIsCreated()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        var earlier = await factory.StartRunAsync(client, player, "hero.a");

        var locked = await RefusedAsync(() => factory.StartRunAsync(client, player, "hero.a", "hero.m2"));
        var unknown = await RefusedAsync(() => factory.StartRunAsync(client, player, "nobody"));

        Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.CharacterLocked), (locked.StatusCode, locked.ErrorCode));
        Assert.Equal(ApiErrors.CharacterLocked, unknown.ErrorCode);
        Assert.Equal(earlier.RunId,   // the refused start replaced nothing
            await factory.ScalarAsync<Guid>("SELECT run_id FROM run_locks WHERE player_id = $1 AND ended_at IS NULL", player));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM run_locks"));
    }

    [Fact]
    public async Task RunStart_ARetiredCardStaysInThePool_WhileOwned()
    {
        await using var factory = await FactoryAsync();
        var (client, player) = await PlayerAsync(factory, Name());
        await OwnAsync(factory, player, "item.k1");
        await SeedAsync(factory, new CardCatalogFile("fixture-2", [.. Catalog().Cards.Where(c => c.Id != "item.k1")]));

        var run = await factory.StartRunAsync(client, player, "hero.a");

        Assert.Contains("item.k1", run.CardPool!);
    }

    [Fact]
    public async Task RunStart_WithCardsOnButNoCatalogSeeded_StartsAsBefore_NoPool()
    {
        // An Economy that has seeded nothing yet has nothing to enforce: it must not refuse every run.
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await factory.MigrateAsync();
        var (client, player) = await PlayerAsync(factory, Name());

        var run = await factory.StartRunAsync(client, player, "anybody");

        Assert.Null(run.CardPool);
        Assert.Null(run.UnlockedCharacterIds);
    }

    // ---- the rules admin ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Admin_CardRates_MustKeepCraftAboveDust_AndNeedTheRole()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var (player, _) = await PlayerAsync(factory, Name());

        var good = await admin.PutCardRateAsync(new CardRateRequest(CardRarities.Epic, 120, 480), Ct);
        var loop = await RefusedAsync(() => admin.PutCardRateAsync(new CardRateRequest(CardRarities.Epic, 400, 400), Ct));
        var unknown = await RefusedAsync(() => admin.PutCardRateAsync(new CardRateRequest("shiny", 1, 2), Ct));
        var forbidden = await RefusedAsync(() => player.PutCardRateAsync(new CardRateRequest(CardRarities.Epic, 1, 2), Ct));
        var forbiddenList = await RefusedAsync(() => player.ListCardRatesAsync(Ct));

        Assert.Equal((2, 120, 480), (good.Version, good.DustValue, good.CraftCost));
        Assert.Equal(ApiErrors.CardRuleInvalid, loop.ErrorCode);
        Assert.Equal(ApiErrors.CardRuleInvalid, unknown.ErrorCode);
        Assert.Equal((HttpStatusCode.Forbidden, ApiErrors.AdminRequired), (forbidden.StatusCode, forbidden.ErrorCode));
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenList.StatusCode);
        Assert.Equal(120, (await admin.ListCardRatesAsync(Ct)).Rates.Single(r => r.Rarity == CardRarities.Epic).DustValue);
        Assert.Equal(120, (await player.GetCardCatalogAsync(Ct)).Cards.Single(c => c.Id == "item.e1").DustValue);   // the put deleted the cache
    }

    [Fact]
    public async Task Admin_ARateChange_AppliesToLaterDusts_AndTheLedgerNamesTheVersion()
    {
        await using var factory = await FactoryAsync();
        var (admin, _) = await PlayerAsync(factory, "designer");
        var (client, player) = await PlayerAsync(factory, Name());
        await OwnAsync(factory, player, "item.e1");
        await admin.PutCardRateAsync(new CardRateRequest(CardRarities.Epic, 130, 520), Ct);

        var dusted = await client.DustCardAsync("item.e1", Guid.NewGuid(), Ct);

        Assert.Equal((130, 2), (dusted.DustGained, dusted.RateVersion));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger WHERE rule_ref = 'rate:epic:2' AND delta = 130"));
    }

    // ---- reads and auth ----------------------------------------------------------------------------------------------

    /// <summary>The abandon's Economy half is the internal fence call: it needs a token too.</summary>
    [Fact]
    public async Task EveryCardEndpoint_NeedsAToken()
    {
        await using var factory = await FactoryAsync();
        var anonymous = new GameServerClient(factory.CreateClient());
        using var anonymousHttp = factory.CreateClient();
        // Explicit bodies (review fix): the session-starting test helpers would be refused at /account/session first, and the
        // endpoints themselves would go unchecked.
        var action = new AccountActionRequest(Guid.NewGuid(), 1, 0);

        var errors = new[]
        {
            await RefusedAsync(() => anonymous.GetCardCatalogAsync(Ct)), await RefusedAsync(() => anonymous.GetPacksAsync(Ct)),
            await RefusedAsync(() => anonymous.GetCollectionAsync(Ct)), await RefusedAsync(() => anonymous.OpenPackAsync(StarterPack, action, Ct)),
            await RefusedAsync(() => anonymous.BuyPackAsync(StarterPack, new PackBuyRequest(Guid.NewGuid(), 1, 1, 0), Ct)),
            await RefusedAsync(() => anonymous.RefundPacksAsync(new PackRefundsRequest(1), Ct)),
            await RefusedAsync(() => anonymous.DustCardAsync("item.k1", action, Ct)),
            await RefusedAsync(() => anonymous.CraftCardAsync("item.k1", action, Ct)),
            await RefusedAsync(() => factory.FenceAsync(Guid.NewGuid(), 1, anonymousHttp)),
            await RefusedAsync(() => anonymous.StartAccountSessionAsync(Ct)),
        };

        Assert.All(errors, e => Assert.Equal(HttpStatusCode.Unauthorized, e.StatusCode));
    }

    [Fact]
    public async Task AccountActions_WithPostgresUnreachable_Answer503()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack, database: StackFixture.Unreachable.Postgres);
        var (client, _) = await PlayerAsync(factory, "alice");

        // Explicit bodies (review fix): through the test helpers the 503 would come from /account/session, not these endpoints.
        var open = await RefusedAsync(() => client.OpenPackAsync(StarterPack, new AccountActionRequest(Guid.NewGuid(), 1, 0), Ct));
        var buy = await RefusedAsync(() => client.BuyPackAsync(StarterPack, new PackBuyRequest(Guid.NewGuid(), 1, 1, 0), Ct));
        var collection = await RefusedAsync(() => client.GetCollectionAsync(Ct));
        var session = await RefusedAsync(() => client.StartAccountSessionAsync(Ct));   // spec account-session 4, row 9

        Assert.Equal(HttpStatusCode.ServiceUnavailable, open.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, buy.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, collection.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, session.StatusCode);
    }

    /// <summary>The abandon's Economy half is the internal fence call: with Postgres down it is 503 too.</summary>
    [Fact]
    public async Task EveryOtherCardEndpoint_WithPostgresUnreachable_Answers503_NeverA500()
    {
        // The catalogs fall back to Postgres on a Redis miss, and the admin calls reach it after the role check.
        await using var factory = await EconomyFactory.CreateAsync(stack, database: StackFixture.Unreachable.Postgres);
        var (player, _) = await PlayerAsync(factory, "alice");
        var (admin, _) = await PlayerAsync(factory, "designer");
        var pack = Pack("p", 10, 5, new Dictionary<string, int> { [CardRarities.Common] = 10_000 });

        var failures = new[]
        {
            await RefusedAsync(() => player.GetCardCatalogAsync(Ct)),
            await RefusedAsync(() => player.GetPacksAsync(Ct)),
            await RefusedAsync(() => player.DustCardAsync("item.k1", Guid.NewGuid(), Ct)),
            await RefusedAsync(() => player.CraftCardAsync("item.k1", Guid.NewGuid(), Ct)),
            await RefusedAsync(() => factory.FenceAsync(Guid.NewGuid(), 1)),
            await RefusedAsync(() => admin.ListPackTypesAsync(Ct)),
            await RefusedAsync(() => admin.ListCardRatesAsync(Ct)),
            await RefusedAsync(() => admin.PutPackTypeAsync(pack, Ct)),
            await RefusedAsync(() => admin.PutCardRateAsync(new CardRateRequest(CardRarities.Epic, 100, 400), Ct)),
        };

        Assert.All(failures, e => Assert.Equal(HttpStatusCode.ServiceUnavailable, e.StatusCode));
    }
}
