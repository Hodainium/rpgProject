using Microsoft.Extensions.DependencyInjection;
using Rpg.Contracts.Cards;
using Rpg.Economy.Cards;

namespace Rpg.EconomyApi.Tests.Infrastructure;

/// <summary>
/// The Economy suite's card fixtures: the API suite's catalog shape (spec card-collection 6) in small, a core set and one
/// expansion. Never the demo's content. Accounts, wallets and holdings are written straight into Economy's own tables.
/// </summary>
public static class EconomyFixtures
{
    public const string Core = "core";
    public const string Descent = "descent";
    public const string StarterPack = "descent-pack";

    public static readonly string[] CoreItems = ["item.core1", "item.core2"];
    public static readonly string[] CoreCharacters = ["hero.a", "hero.b"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static CardCatalogFile Catalog() => new("fixture-econ",
    [
        new("hero.a", CardKinds.Character, CardRarities.Mythic, Core, true, []),
        new("hero.b", CardKinds.Character, CardRarities.Mythic, Core, true, []),
        new("hero.m1", CardKinds.Character, CardRarities.Mythic, Descent, false, []),
        new("item.core1", CardKinds.Item, CardRarities.Common, Core, true, ["Pool.Treasure"]),
        new("item.core2", CardKinds.Item, CardRarities.Rare, Core, true, ["Pool.Treasure"]),
        new("item.k1", CardKinds.Item, CardRarities.Common, Descent, false, ["Pool.Treasure"]),
        new("item.k2", CardKinds.Item, CardRarities.Common, Descent, false, ["Pool.Shop"]),
        new("item.r1", CardKinds.Item, CardRarities.Rare, Descent, false, ["Pool.Treasure"]),
        new("item.e1", CardKinds.Item, CardRarities.Epic, Descent, false, ["Pool.Treasure"]),
        new("item.l1", CardKinds.Item, CardRarities.Legendary, Descent, false, ["Pool.Cache"]),
    ]);

    public static CardEconomySeed EconomySeed() => new(
    [
        new CardRateRequest(CardRarities.Common, 5, 40), new CardRateRequest(CardRarities.Rare, 20, 100),
        new CardRateRequest(CardRarities.Epic, 100, 400), new CardRateRequest(CardRarities.Legendary, 400, 1600),
        new CardRateRequest(CardRarities.Mythic, 800, 3200),
    ],
    [
        new PackTypeRequest(StarterPack, "Descent Pack", 100, 5,
            new Dictionary<string, int>
            {
                [CardRarities.Common] = 7210, [CardRarities.Rare] = 2200, [CardRarities.Epic] = 450, [CardRarities.Legendary] = 100,
                [CardRarities.Mythic] = 40,
            }, [Descent], false, new Dictionary<string, int>(), new Dictionary<string, int>(), CardRarities.Rare),
    ]);

    /// <summary>A pack type over one set (the API suite's helper, spec card-collection 6).</summary>
    public static PackTypeRequest Pack(string id, int price, int count, Dictionary<string, int> odds,
        Dictionary<string, int>? pity = null, Dictionary<string, int>? first = null, string? min = null, bool retired = false,
        string set = Descent) =>
        new(id, id, price, count, odds, [set], retired, pity ?? new Dictionary<string, int>(), first ?? new Dictionary<string, int>(), min);

    /// <summary>Common cards only (two here): duplicates are certain in a five-card pack.</summary>
    public static PackTypeRequest CommonsOnly(string id, int price = 10, int count = 5) =>
        Pack(id, price, count, new Dictionary<string, int> { [CardRarities.Common] = 10_000 });

    public static async Task SeedAsync(EconomyFactory factory)
    {
        var store = factory.Services.GetRequiredService<CardStore>();
        await factory.MigrateAsync();
        await store.SeedCatalogAsync(Catalog(), DateTimeOffset.UtcNow, Ct);
        await store.SeedEconomyAsync(EconomySeed(), 100_000, 100_000, DateTimeOffset.UtcNow, Ct);
        await factory.Services.GetRequiredService<Catalogs>().RefreshAsync();   // as the seeder does
    }

    /// <summary>Sets a player's gems and dust straight in Economy's tables.</summary>
    public static async Task GrantAsync(EconomyFactory factory, Guid playerId, int gems = 0, int dust = 0)
    {
        await factory.MigrateAsync();
        await factory.ExecuteAsync(
            "INSERT INTO accounts (player_id, display_name, created_at) VALUES ($1, 'p', now()) ON CONFLICT DO NOTHING", playerId);
        await factory.ExecuteAsync(
            "INSERT INTO wallets (player_id, gems, dust) VALUES ($1, $2, $3) ON CONFLICT (player_id) DO UPDATE SET gems = $2, dust = $3",
            playerId, (long)gems, (long)dust);
    }

    /// <summary>Gives a player a card directly, acquired at <paramref name="at"/> (now by default), as a pack would.</summary>
    public static async Task OwnAsync(EconomyFactory factory, Guid playerId, string cardId, DateTimeOffset? at = null)
    {
        await factory.MigrateAsync();
        await factory.ExecuteAsync(
            "INSERT INTO accounts (player_id, display_name, created_at) VALUES ($1, 'p', now()) ON CONFLICT DO NOTHING", playerId);
        await factory.ExecuteAsync(
            "INSERT INTO card_holdings (player_id, card_id, acquired_at, source) VALUES ($1, $2, $3, 'pack')",
            playerId, cardId, (at ?? DateTimeOffset.UtcNow).ToUniversalTime());
        await factory.ExecuteAsync(
            "INSERT INTO card_ledger (player_id, card_id, delta, reason, idempotency_key) VALUES ($1, $2, 1, 'pack', $3)",
            playerId, cardId, $"own:{playerId}:{cardId}:{Guid.NewGuid():N}");
    }

    /// <summary>A reward rule paying <paramref name="gems"/> for each boss id, effective long ago (as the worker suite's).</summary>
    public static async Task BossRulesAsync(EconomyFactory factory, int gems = 10, params string[] bosses)
    {
        await factory.MigrateAsync();
        foreach (var boss in bosses.Length == 0 ? ["boss.lich", "boss.golem"] : bosses)
        {
            await factory.ExecuteAsync(
                """
                INSERT INTO reward_rules (challenge_id, currency, amount, version, effective_from, created_by)
                VALUES ($1, 'gems', $2, 1, '2020-01-01T00:00:00Z', 'test')
                """, "boss/" + boss, gems);
        }
    }
}
