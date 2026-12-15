using System.Text.Json;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec economy-split 3.4, 6: a golden v1 envelope of every economy fact, the topic and type names pinned, and the committed JSON
/// Schemas (G11; the registry's BACKWARD check runs in the API suite with the run facts'). Written with <c>RPG_WRITE_GOLDENS=1</c>
/// when missing, as <see cref="FactContractTests"/>' (named <c>economy-fact-*</c>, so the run facts' golden sweep never reads them).
/// </summary>
public class EconomyFactContractTests
{
    private static readonly Guid Player = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01");
    private static readonly Guid RunId = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b");
    private static readonly DateTimeOffset At = new(2026, 12, 7, 9, 30, 15, 125, TimeSpan.Zero);

    private static FactEnvelope<T> Envelope<T>(string type, string id, T payload, Guid? runId = null) =>
        new(Guid.Parse(id), type, 1, At, Player, runId ?? Guid.Empty, payload);

    public static TheoryData<string, object> Goldens() => new()
    {
        {
            "economy-fact-gems-credited.v1.json",
            Envelope(EconomyFactTypes.GemsCredited, "5b1e9a52-58f6-5c1c-9f11-0a1c2d3e4f50",
                new GemsCredited(25, 125, GemsCreditedReasons.CompletionMark, "boss/boss.lich", "warrior",
                    "019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b/f1/c12", "w:2026-49:0:0", 3, 14), RunId)
        },
        {
            "economy-fact-gems-credited-refund.v1.json",
            Envelope(EconomyFactTypes.GemsCredited, "6c2f0b63-69a7-5d2d-8a22-1b2d3e4f5061",
                new GemsCredited(300, 300, GemsCreditedReasons.Refund, null, null, null, null, null, 9))
        },
        {
            "economy-fact-pack-bought.v1.json",
            Envelope(EconomyFactTypes.PackBought, "7d3a1c74-7ab8-5e3e-9b33-2c3e4f506172", new PackBought("descent-pack", 4, 2, 100, 50, 15))
        },
        {
            "economy-fact-pack-opened.v1.json",
            Envelope(EconomyFactTypes.PackOpened, "8e4b2d85-8bc9-5f4f-8c44-3d4f50617283",
                new PackOpened(Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a77"), "descent-pack", 4,
                [
                    new PackCardFact("item.ember_ring", "Rare", false, 0, false),
                    new PackCardFact("item.lucky_coin", "Common", true, 5, false),
                    new PackCardFact("hero.lich", "Mythic", false, 0, true),
                ], 45, 16))
        },
        {
            "economy-fact-pack-refunded.v1.json",
            Envelope(EconomyFactTypes.PackRefunded, "9f5c3e96-9cda-5a50-9d55-4e5061728394", new PackRefunded("descent-pack", 3, 300, 4))
        },
        {
            "economy-fact-card-dusted.v1.json",
            Envelope(EconomyFactTypes.CardDusted, "a06d4fa7-adeb-5b61-8e66-5f61728394a5", new CardDusted("item.ember_ring", "Rare", 20, 65, 17))
        },
        {
            "economy-fact-card-crafted.v1.json",
            Envelope(EconomyFactTypes.CardCrafted, "b17e50b8-befc-5c72-9f77-6072839405b6", new CardCrafted("item.ember_ring", "Rare", 80, 5, 18))
        },
        {
            "economy-fact-player-session-started.v1.json",
            Envelope(EconomyFactTypes.PlayerSessionStarted, "c28f61c9-cf0d-5d83-8088-718394a516c7", new PlayerSessionStarted(7))
        },
        // Spec player-inbox 3.2: a gift held for the player, and its claim (GemsCredited with the additive GiftId).
        {
            "economy-fact-gift-sent.v1.json",
            Envelope(EconomyFactTypes.GiftSent, "d3906fda-d01e-5e94-9199-8294a5b617d8",
                new GiftSent(Gift, 50, "Sorry for the downtime", "Thanks for playing: here are some gems.", "developers"))
        },
        {
            "economy-fact-gems-credited-gift-claim.v1.json",
            Envelope(EconomyFactTypes.GemsCredited, "e4a170eb-e12f-5fa5-8aaa-93a5b6c728e9",
                new GemsCredited(50, 175, GemsCreditedReasons.GiftClaim, null, null, null, null, null, 19, Gift))
        },
        // Spec analytics-economy AE12: a challenge grant carries the plain challenge id and its tier apart.
        {
            "economy-fact-gems-credited-challenge-grant.v1.json",
            Envelope(EconomyFactTypes.GemsCredited, "f5b281fc-f230-5ab6-9bbb-a4b6c7d839fa",
                new GemsCredited(150, 325, GemsCreditedReasons.ChallengeGrant, "slime_slayer", null, null, "2026-W50", null, 20,
                    Tier: 2), RunId)
        },
        // Spec data-retention DR15: a gift never claimed, recorded as expired by Economy's gift_expiry rule.
        {
            "economy-fact-gift-expired.v1.json",
            Envelope(EconomyFactTypes.GiftExpired, "0a6c3b2d-1e4f-5a07-8b19-2c3d4e5f6a7b",
                new GiftExpired(Gift, 50, new DateTimeOffset(2026, 11, 7, 9, 30, 15, 125, TimeSpan.Zero), At))
        },
    };

    private static readonly Guid Gift = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a88");

    /// <summary>Spec player-inbox 3.2: a credit without a gift writes no giftId, so every earlier GemsCredited is byte-identical.</summary>
    [Fact]
    public void GemsCredited_WithoutAGift_WritesNoGiftId()
    {
        var json = JsonSerializer.Serialize(new GemsCredited(300, 300, GemsCreditedReasons.Refund, null, null, null, null, null, 9),
            RpgJson.Options);
        Assert.DoesNotContain("giftId", json, StringComparison.Ordinal);
        Assert.DoesNotContain("tier", json, StringComparison.Ordinal);   // spec analytics-economy AE12: only a grant has one
    }

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Envelope_MatchesGoldenVector_ByteForByte(string file, object record) =>
        Assert.Equal(FactContractTests.ReadGolden(file, record), JsonSerializer.Serialize(record, record.GetType(), RpgJson.Options));

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Envelope_RoundTrips(string file, object record)
    {
        var golden = FactContractTests.ReadGolden(file, record);
        var parsed = JsonSerializer.Deserialize(golden, record.GetType(), RpgJson.Options)!;
        Assert.Equal(golden, JsonSerializer.Serialize(parsed, record.GetType(), RpgJson.Options));
    }

    [Fact]
    public void EveryEconomyFactType_HasAGolden()
    {
        var covered = Goldens()
            .Select(row => JsonSerializer.SerializeToElement(row.Data.Item2, row.Data.Item2.GetType(), RpgJson.Options))
            .Select(json => json.GetProperty("type").GetString()!).Distinct().Order();
        Assert.Equal(EconomyFactTypes.All.Order(), covered);
    }

    [Fact]
    public void TheTopicTypesAndReasons_ArePinned()
    {
        Assert.Equal("economy.facts", EconomyFactTopics.EconomyFacts);
        Assert.Equal(["GemsCredited", "PackBought", "PackOpened", "PackRefunded", "CardDusted", "CardCrafted", "PlayerSessionStarted",
            "GiftSent", "GiftExpired"], EconomyFactTypes.All);
        Assert.Equal(("completion_mark", "challenge_grant", "refund", "admin_grant", "gift_claim"),
            (GemsCreditedReasons.CompletionMark, GemsCreditedReasons.ChallengeGrant, GemsCreditedReasons.Refund,
             GemsCreditedReasons.AdminGrant, GemsCreditedReasons.GiftClaim));
        Assert.Empty(EconomyFactTypes.All.Intersect(FactTypes.All));   // one label space for every fact counter
    }

    public static TheoryData<string, Type> SchemaTypes() => new()
    {
        { EconomyFactTypes.GemsCredited, typeof(FactEnvelope<GemsCredited>) },
        { EconomyFactTypes.PackBought, typeof(FactEnvelope<PackBought>) },
        { EconomyFactTypes.PackOpened, typeof(FactEnvelope<PackOpened>) },
        { EconomyFactTypes.PackRefunded, typeof(FactEnvelope<PackRefunded>) },
        { EconomyFactTypes.CardDusted, typeof(FactEnvelope<CardDusted>) },
        { EconomyFactTypes.CardCrafted, typeof(FactEnvelope<CardCrafted>) },
        { EconomyFactTypes.PlayerSessionStarted, typeof(FactEnvelope<PlayerSessionStarted>) },
        { EconomyFactTypes.GiftSent, typeof(FactEnvelope<GiftSent>) },
        { EconomyFactTypes.GiftExpired, typeof(FactEnvelope<GiftExpired>) },
    };

    [Theory]
    [MemberData(nameof(SchemaTypes))]
    public void TheGeneratedSchema_IsTheCommittedOne(string type, Type envelope)
    {
        var path = Path.Combine(FactContractTests.SchemaDirectory(), $"{type}.v1.json");
        var generated = FactContractTests.GenerateSchema(envelope);
        if (!File.Exists(path) && Environment.GetEnvironmentVariable("RPG_WRITE_GOLDENS") == "1")
        {
            File.WriteAllText(path, generated);
        }

        Assert.True(File.Exists(path), $"{path} is missing: generate it with RPG_WRITE_GOLDENS=1, review it, commit it");
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), generated);
    }

    /// <summary>G11: every committed economy golden still deserializes into the current record.</summary>
    [Fact]
    public void EveryCommittedEconomyGolden_StillDeserializes()
    {
        var byType = SchemaTypes().ToDictionary(row => (string)row.Data.Item1, row => (Type)row.Data.Item2);
        var goldens = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "golden"), "economy-fact-*.json");
        Assert.NotEmpty(goldens);
        foreach (var file in goldens)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var type = document.RootElement.GetProperty("type").GetString()!;
            Assert.NotNull(JsonSerializer.Deserialize(document.RootElement, byType[type], RpgJson.Options));
        }
    }
}
