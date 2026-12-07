using System.Net;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Cards;
using Rpg.Economy.Cards;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests;
using Rpg.GameServerApi.Tests.Infrastructure;
using static Rpg.EconomyApi.Tests.Infrastructure.EconomyFixtures;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec economy-split 6 (PR 4a, user 2026-12-07): a representative subset of the API suite's card rules (CardCollectionTests),
/// ported as they are onto the Economy service and its own tables: replays, request keys, concurrency, duplicates, pity, the
/// stored draw seed, pack inventory, refunds, dust, craft, the admin's versioning and player isolation. 4b ports the rest and
/// deletes the API's copies. The bodies are the API tests', with Economy's factory and fixtures.
/// </summary>
[Collection(StackCollection.Name)]
public class CardRuleTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Name([System.Runtime.CompilerServices.CallerMemberName] string test = "") => $"{test}-{Guid.NewGuid():N}";

    private async Task<EconomyFactory> SeededAsync()
    {
        var factory = await EconomyFactory.CreateAsync(stack);
        await SeedAsync(factory);
        return factory;
    }

    private static GameServerClient Admin(EconomyFactory factory) => factory.Player(Name("designer"), PlayerAuth.EconomyAdminRole).Client;

    private static async Task<GameServerApiException> RefusedAsync(Func<Task> call) =>
        await Assert.ThrowsAsync<GameServerApiException>(call);

    private static Task AddPackAsync(EconomyFactory factory, PackTypeRequest pack) => Admin(factory).PutPackTypeAsync(pack, Ct);

    private static Task<PackOpenResponse> OpenAsync(GameServerClient client, string pack = StarterPack, Guid? key = null) =>
        client.OpenPackAsync(pack, key ?? Guid.NewGuid(), Ct);

    private static Task<PackBuyResponse> BuyAsync(GameServerClient client, string pack = StarterPack, int count = 1, Guid? key = null) =>
        client.BuyPackAsync(pack, key ?? Guid.NewGuid(), count, Ct);

    private static async Task<PackOpenResponse> BuyAndOpenAsync(GameServerClient client, string pack = StarterPack)
    {
        await BuyAsync(client, pack);
        return await OpenAsync(client, pack);
    }

    private static Task<long> CountAsync(EconomyFactory factory, string sql) => factory.ScalarAsync<long>(sql);

    /// <summary>Spec pack-shop 3.2: the inventory equals the pack ledger's sum per (player, pack), and never goes below 0.</summary>
    private static async Task AssertPackLedgerAsync(EconomyFactory factory) =>
        Assert.Equal(0L, await CountAsync(factory,
            """
            SELECT count(*) FROM (
              SELECT player_id, pack_id, sum(delta) AS owned FROM pack_ledger GROUP BY player_id, pack_id) l
            FULL JOIN pack_inventory i USING (player_id, pack_id)
            WHERE COALESCE(l.owned, 0) <> COALESCE(i.count, 0) OR COALESCE(i.count, 0) < 0
            """));

    /// <summary>The holdings equal the card ledger's sum per card, always 0 or 1 (spec card-collection 6).</summary>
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

    // ---- packs -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task OpenPack_Replayed_SpendsOnce_AndReturnsTheSameCards()
    {
        await using var factory = await SeededAsync();
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 250);
        await BuyAsync(client, count: 2);
        var key = Guid.NewGuid();

        var first = await OpenAsync(client, key: key);
        var again = await OpenAsync(client, key: key);

        Assert.Equal(first, again with { Cards = first.Cards });
        Assert.Equal(first.Cards, again.Cards);
        Assert.Equal(1, again.PacksLeft);
        var collection = await client.GetCollectionAsync(Ct);
        Assert.Equal(50, collection.Gems);
        Assert.Equal([new OwnedPackDto(StarterPack, 1)], collection.OwnedPacks);   // one pack spent, not two
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM pack_openings"));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM pack_ledger WHERE reason = 'open'"));
    }

    [Fact]
    public async Task RequestKey_ReusedForAnotherAction_IsRejected()
    {
        await using var factory = await SeededAsync();
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 250);
        await OwnAsync(factory, player, "item.k1");
        var key = Guid.NewGuid();
        await BuyAsync(client);
        await OpenAsync(client, key: key);

        var error = await RefusedAsync(() => client.DustCardAsync("item.k1", key, Ct));

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RequestKeyReused), (error.StatusCode, error.ErrorCode));
    }

    [Fact]
    public async Task BuyPack_Concurrent_NeverOverdraws()
    {
        await using var factory = await SeededAsync();
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 100);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            try
            {
                await BuyAsync(client);
                return (Ok: true, Code: 0);
            }
            catch (GameServerApiException error)
            {
                return (Ok: false, Code: error.ErrorCode ?? 0);
            }
        }));

        Assert.Equal(1, results.Count(r => r.Ok));
        Assert.All(results.Where(r => !r.Ok), r => Assert.Equal(ApiErrors.InsufficientCurrency, r.Code));
        var collection = await client.GetCollectionAsync(Ct);
        Assert.Equal(0, collection.Gems);
        Assert.Equal([new OwnedPackDto(StarterPack, 1)], collection.OwnedPacks);
        await AssertPackLedgerAsync(factory);
    }

    [Fact]
    public async Task OpenPack_ADuplicate_IsAutoDusted_NeverASecondHolding()
    {
        await using var factory = await SeededAsync();
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 100);
        await AddPackAsync(factory, CommonsOnly("commons", price: 10));   // two commons here, five draws: at least three duplicates

        var opened = await BuyAndOpenAsync(client, "commons");

        var fresh = opened.Cards.Count(c => !c.Duplicate);
        var duplicates = opened.Cards.Count(c => c.Duplicate);
        Assert.Equal(5, opened.Cards.Count);
        Assert.Equal(opened.Cards.Select(c => c.CardId).Distinct().Count(), fresh);   // each card is new once, then a duplicate
        Assert.True(duplicates >= 3, $"five draws from two cards hold at least three duplicates, got {duplicates}");
        Assert.All(opened.Cards.Where(c => c.Duplicate), c => Assert.Equal(5, c.DustGained));
        var collection = await client.GetCollectionAsync(Ct);
        Assert.Equal(fresh, collection.Owned.Count);
        Assert.Equal(duplicates * 5, collection.Dust);
        Assert.Equal((long)duplicates, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger WHERE reason = 'duplicate'"));
        await AssertCardLedgerAsync(factory);
        await AssertDustLedgerAsync(factory);
    }

    [Fact]
    public async Task OpenPack_IsReproducibleFromTheStoredSeed()
    {
        await using var factory = await SeededAsync();
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 100);

        var opened = await BuyAndOpenAsync(client);

        await using var command = factory.Data.CreateCommand("SELECT draw_seed, pity_before::text FROM pack_openings");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        var seed = reader.GetInt64(0);
        var before = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(reader.GetString(1))!;
        var pack = (await client.GetPacksAsync(Ct)).Packs.Single();
        var eligible = (await client.GetCardCatalogAsync(Ct)).Cards.Where(c => !c.Core && !c.Retired && c.SetId == Descent)
            .GroupBy(c => c.Rarity).ToDictionary(g => g.Key, g => (IReadOnlyList<string>)[.. g.Select(c => c.Id).Order(StringComparer.Ordinal)]);

        var redrawn = PackDrawer.Draw(seed, new PackConfig(pack.CardCount, pack.OddsPer10000, pack.MinRarityPerPack, pack.PityPacks),
            eligible, before);

        Assert.Equal(seed.ToString(), opened.DrawSeed);
        Assert.Equal(opened.Cards.Select(c => c.CardId), redrawn.Cards.Select(c => c.CardId));
    }

    [Fact]
    public async Task Concurrent_opens_spend_one_pack_each()
    {
        await using var factory = await SeededAsync();
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 200);
        await BuyAsync(client, count: 2);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            try
            {
                await OpenAsync(client);
                return (Ok: true, Code: 0);
            }
            catch (GameServerApiException error)
            {
                return (Ok: false, Code: error.ErrorCode ?? 0);
            }
        }));

        Assert.Equal(2, results.Count(r => r.Ok));
        Assert.All(results.Where(r => !r.Ok), r => Assert.Equal(ApiErrors.NoPackOwned, r.Code));
        Assert.Empty((await client.GetCollectionAsync(Ct)).OwnedPacks);
        Assert.Equal(2L, await CountAsync(factory, "SELECT count(*) FROM pack_openings"));
        Assert.Equal(0L, await CountAsync(factory, "SELECT count(*) FROM pack_inventory WHERE count <> 0"));
        await AssertPackLedgerAsync(factory);
        await AssertCardLedgerAsync(factory);
    }

    [Fact]
    public async Task Retired_pack_type_still_opens_owned_packs()
    {
        await using var factory = await SeededAsync();
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 100);
        var commons = new Dictionary<string, int> { [CardRarities.Common] = 10_000 };
        var pity = new Dictionary<string, int> { [CardRarities.Legendary] = 50 };
        await AddPackAsync(factory, Pack("old", 10, 5, commons, pity: pity));
        await BuyAsync(client, "old", 2);
        await AddPackAsync(factory, Pack("old", 10, 5, commons, pity: pity, retired: true));   // version 2, retired

        var opened = await OpenAsync(client, "old");
        var buy = await RefusedAsync(() => BuyAsync(client, "old"));

        Assert.Equal((2, 5, 1), (opened.PackVersion, opened.Cards.Count, opened.PacksLeft));   // its last version
        Assert.Equal(ApiErrors.PackUnavailable, buy.ErrorCode);   // but it is no longer sold
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM pack_ledger WHERE reason = 'buy' AND pack_version = 1"));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM pack_ledger WHERE reason = 'open' AND pack_version = 2"));
        Assert.Equal(1, (await client.GetCollectionAsync(Ct)).Pity.Single(p => p.PackId == "old").MissedPacks[CardRarities.Legendary]);
    }

    [Fact]
    public async Task Inventory_equals_ledger_sum()
    {
        await using var factory = await SeededAsync();
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 2000);
        await AddPackAsync(factory, CommonsOnly("commons", price: 10));
        await AddPackAsync(factory, CommonsOnly("alpha", price: 10));

        await BuyAsync(client, count: 3);
        await BuyAsync(client, "commons", 5);
        await OpenAsync(client);
        await BuyAsync(client, "alpha", 1);
        await OpenAsync(client, "commons");
        await OpenAsync(client, "commons");
        await BuyAsync(client, count: 1);
        await OpenAsync(client, "alpha");
        await RefusedAsync(() => OpenAsync(client, "alpha"));

        // Sorted by pack id, the empty "alpha" left out.
        Assert.Equal([new OwnedPackDto("commons", 3), new OwnedPackDto(StarterPack, 3)], (await client.GetCollectionAsync(Ct)).OwnedPacks);
        Assert.Equal(8L, await CountAsync(factory, "SELECT count(*) FROM pack_ledger"));   // 4 buys, 4 opens; the refusal wrote none
        await AssertPackLedgerAsync(factory);
    }

    [Fact]
    public async Task Refund_TwoVisitsAtOnce_PayOnce()
    {
        await using var factory = await SeededAsync();
        var admin = Admin(factory);
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 100);
        var commons = new Dictionary<string, int> { [CardRarities.Common] = 10_000 };
        await AddPackAsync(factory, Pack("old", 10, 5, commons));
        await BuyAsync(client, "old", 4);
        await admin.PutPackTypeAsync(Pack("old", 10, 5, commons, retired: true) with { RefundUnopened = true }, Ct);

        // Two devices open the page at once, then once more: the account lock and the unique keys pay once.
        var visits = await Task.WhenAll(client.RefundPacksAsync(Ct), client.RefundPacksAsync(Ct));
        var again = await client.RefundPacksAsync(Ct);

        Assert.Equal(1, visits.Sum(v => v.Refunded.Count));
        Assert.Empty(again.Refunded);
        Assert.Equal(100, (await client.GetCollectionAsync(Ct)).Gems);
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger WHERE reason = 'pack_refund'"));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM pack_ledger WHERE reason = 'refund'"));
        await AssertPackLedgerAsync(factory);
    }

    // ---- pity ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Pity_TheNthPackHoldsTheRarity_FlaggedAndTheCounterResets()
    {
        await using var factory = await SeededAsync();
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 1000);
        await AddPackAsync(factory, Pack("pity3", 10, 5, new Dictionary<string, int> { [CardRarities.Common] = 10_000 },
            pity: new Dictionary<string, int> { [CardRarities.Legendary] = 3 }));

        await BuyAsync(client, "pity3", 3);
        var first = await OpenAsync(client, "pity3");
        var second = await OpenAsync(client, "pity3");
        var counters = (await client.GetCollectionAsync(Ct)).Pity.Single(p => p.PackId == "pity3").MissedPacks[CardRarities.Legendary];
        var third = await OpenAsync(client, "pity3");

        Assert.DoesNotContain(first.Cards.Concat(second.Cards), c => c.Rarity == CardRarities.Legendary);
        Assert.Equal(2, counters);
        var forced = Assert.Single(third.Cards, c => c.Pity);
        Assert.Equal(CardRarities.Legendary, forced.Rarity);
        Assert.Equal(0, (await client.GetCollectionAsync(Ct)).Pity.Single(p => p.PackId == "pity3").MissedPacks[CardRarities.Legendary]);
    }

    [Fact]
    public async Task Pity_CountersArePerPackType_AndAReplayCountsOnce()
    {
        await using var factory = await SeededAsync();
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 1000);
        var pity = new Dictionary<string, int> { [CardRarities.Legendary] = 50 };
        await AddPackAsync(factory, Pack("pa", 10, 5, new Dictionary<string, int> { [CardRarities.Common] = 10_000 }, pity: pity));
        await AddPackAsync(factory, Pack("pb", 10, 5, new Dictionary<string, int> { [CardRarities.Common] = 10_000 }, pity: pity));
        var key = Guid.NewGuid();
        await BuyAsync(client, "pa", 3);

        await OpenAsync(client, "pa", key);
        await OpenAsync(client, "pa", key);   // the same request again
        await OpenAsync(client, "pa");

        var counters = (await client.GetCollectionAsync(Ct)).Pity.ToDictionary(p => p.PackId, p => p.MissedPacks[CardRarities.Legendary]);
        Assert.Equal((2, 0), (counters["pa"], counters["pb"]));
    }

    // ---- dust and craft ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Dust_RemovesTheCard_PaysTheFlatRate_AndReplayPaysOnce()
    {
        await using var factory = await SeededAsync();
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.e1");
        var key = Guid.NewGuid();

        var dusted = await client.DustCardAsync("item.e1", key, Ct);
        var again = await client.DustCardAsync("item.e1", key, Ct);

        Assert.Equal((100, 1, 100), (dusted.DustGained, dusted.RateVersion, dusted.Dust));
        Assert.Equal(dusted, again);
        var collection = await client.GetCollectionAsync(Ct);
        Assert.Empty(collection.Owned);
        Assert.Equal(100, collection.Dust);
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM card_ledger WHERE reason = 'dust'"));
        await AssertCardLedgerAsync(factory);
        await AssertDustLedgerAsync(factory);
    }

    [Fact]
    public async Task Craft_SpendsDust_GrantsTheCard_AndReplayChargesOnce()
    {
        await using var factory = await SeededAsync();
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, dust: 500);
        var key = Guid.NewGuid();

        var crafted = await client.CraftCardAsync("item.e1", key, Ct);
        var again = await client.CraftCardAsync("item.e1", key, Ct);

        Assert.Equal((400, 100), (crafted.DustSpent, crafted.Dust));
        Assert.Equal(crafted, again);
        var collection = await client.GetCollectionAsync(Ct);
        Assert.Equal("craft", Assert.Single(collection.Owned).Source);
        Assert.Equal(100, collection.Dust);
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM card_ledger WHERE reason = 'craft'"));
        await AssertCardLedgerAsync(factory);
    }

    // ---- the rules admin and isolation -------------------------------------------------------------------------------

    [Fact]
    public async Task Admin_PackTypes_AreVersioned_AppendOnly_AndValidated()
    {
        await using var factory = await SeededAsync();
        var admin = Admin(factory);
        var odds = new Dictionary<string, int> { [CardRarities.Common] = 10_000 };

        var v1 = await admin.PutPackTypeAsync(Pack("p", 10, 5, odds), Ct);
        var v2 = await admin.PutPackTypeAsync(Pack("p", 20, 5, odds), Ct);
        var badSum = await RefusedAsync(() => admin.PutPackTypeAsync(Pack("p", 10, 5, new Dictionary<string, int> { [CardRarities.Common] = 9_999 }), Ct));
        var badSet = await RefusedAsync(() => admin.PutPackTypeAsync(Pack("p", 10, 5, odds, set: "no-such-set"), Ct));
        var badFirst = await RefusedAsync(() => admin.PutPackTypeAsync(
            Pack("p", 10, 5, odds, pity: new Dictionary<string, int> { [CardRarities.Epic] = 5 }, first: new Dictionary<string, int> { [CardRarities.Epic] = 9 }), Ct));
        var badMin = await RefusedAsync(() => admin.PutPackTypeAsync(Pack("p", 10, 5, odds, min: CardRarities.Mythic), Ct));
        var badSizes = new[]
        {
            await RefusedAsync(() => admin.PutPackTypeAsync(Pack("p", 10, 4, odds), Ct)),
            await RefusedAsync(() => admin.PutPackTypeAsync(Pack("p", 10, 6, odds), Ct)),
        };

        Assert.Equal((1, 2), (v1.Version, v2.Version));
        Assert.All([badSum, badSet, badFirst, badMin, .. badSizes], e => Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.CardRuleInvalid), (e.StatusCode, e.ErrorCode)));
        Assert.Equal(3L, await CountAsync(factory, "SELECT count(*) FROM pack_types WHERE pack_id = 'p' OR pack_id = 'descent-pack'"));
        Assert.Equal(20, (await admin.ListPackTypesAsync(Ct)).PackTypes.Single(p => p.PackId == "p").PriceGems);
        Assert.Equal(2L, await CountAsync(factory, "SELECT count(*) FROM pack_types WHERE pack_id = 'p' AND created_by <> ''"));
    }

    [Fact]
    public async Task Collection_OfOnePlayer_NeverShowsAnothers()
    {
        await using var factory = await SeededAsync();
        var (alice, a) = factory.Player(Name() + "a");
        var (bob, b) = factory.Player(Name() + "b");
        await OwnAsync(factory, a, "item.e1");
        await GrantAsync(factory, b, gems: 7);

        Assert.Equal(["item.e1"], (await alice.GetCollectionAsync(Ct)).Owned.Select(o => o.CardId));
        Assert.Empty((await bob.GetCollectionAsync(Ct)).Owned);
        Assert.Equal(7, (await bob.GetCollectionAsync(Ct)).Gems);
        var error = await RefusedAsync(() => bob.DustCardAsync("item.e1", Guid.NewGuid(), Ct));
        Assert.Equal(ApiErrors.CardNotOwned, error.ErrorCode);
    }
}
