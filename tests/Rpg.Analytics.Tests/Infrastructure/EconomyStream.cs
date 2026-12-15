using Rpg.Contracts.Facts;

namespace Rpg.Analytics.Tests.Infrastructure;

/// <summary>
/// Spec analytics-economy 6.2: a small model of Economy's and Challenges' fact writing, so tests get the facts those services would
/// publish, in their order: every wallet change one account version up, each fact's balance as of its version (4h PR 5), a refund's
/// gems as their own GemsCredited, a gift's claim as a gift_claim credit, a grant as a challenge_grant credit with its tier (AE12).
/// <see cref="Gems"/> and <see cref="Dust"/> are the model's balances: what Economy's <c>wallets</c> would hold.
/// </summary>
public sealed class EconomyStream(DateTimeOffset? start = null)
{
    private DateTimeOffset _now = start ?? DateTimeOffset.UtcNow.AddHours(-2);
    private readonly Dictionary<Guid, (long Gems, long Dust, long Version)> _wallets = [];

    public List<StreamFact> Facts { get; } = [];

    public long Gems(Guid player) => _wallets.GetValueOrDefault(player).Gems;
    public long Dust(Guid player) => _wallets.GetValueOrDefault(player).Dust;
    public long Version(Guid player) => _wallets.GetValueOrDefault(player).Version;

    /// <summary>The time of the next fact: <paramref name="at"/>, or a second after the last one.</summary>
    private DateTimeOffset Next(DateTimeOffset? at) => _now = at ?? _now + TimeSpan.FromSeconds(1);

    private (long Gems, long Dust, long Version) Change(Guid player, long gems, long dust)
    {
        var (g, d, v) = _wallets.GetValueOrDefault(player);
        return _wallets[player] = (g + gems, d + dust, v + 1);
    }

    private StreamFact Add<T>(string topic, string type, Guid player, T payload, DateTimeOffset? at, Guid? runId = null) where T : notnull
    {
        var id = Guid.NewGuid();
        var fact = new StreamFact(topic, type, id, player, runId ?? Guid.Empty,
            new FactEnvelope<T>(id, type, 1, Next(at), player, runId ?? Guid.Empty, payload));
        Facts.Add(fact);
        return fact;
    }

    public StreamFact Credit(Guid player, int amount, string reason = GemsCreditedReasons.CompletionMark, string? challengeId = null,
        int? tier = null, string? cycleKey = null, Guid? giftId = null, Guid? runId = null, string? characterId = null,
        DateTimeOffset? at = null)
    {
        var wallet = Change(player, amount, 0);
        return Add(EconomyFactTopics.EconomyFacts, EconomyFactTypes.GemsCredited, player,
            new GemsCredited(amount, wallet.Gems, reason, challengeId, characterId, null, cycleKey, null, wallet.Version, giftId, tier),
            at, runId);
    }

    public StreamFact Buy(Guid player, string pack, int count, int priceEach, int packVersion = 1, DateTimeOffset? at = null)
    {
        var wallet = Change(player, -(long)count * priceEach, 0);
        return Add(EconomyFactTopics.EconomyFacts, EconomyFactTypes.PackBought, player,
            new PackBought(pack, packVersion, count, priceEach, wallet.Gems, wallet.Version), at);
    }

    public StreamFact Open(Guid player, string pack, IReadOnlyList<PackCardFact> cards, Guid? openingId = null, int packVersion = 1,
        DateTimeOffset? at = null)
    {
        var wallet = Change(player, 0, cards.Sum(c => c.DustGained));
        return Add(EconomyFactTopics.EconomyFacts, EconomyFactTypes.PackOpened, player,
            new PackOpened(openingId ?? Guid.NewGuid(), pack, packVersion, cards, wallet.Dust, wallet.Version), at);
    }

    /// <summary>Spec pack-shop 2.5: the packs taken back, and their gems as their own credit (reason refund) when there are any.</summary>
    public StreamFact Refund(Guid player, string pack, int count, int gems, int packVersion = 1, DateTimeOffset? at = null)
    {
        var refund = Add(EconomyFactTopics.EconomyFacts, EconomyFactTypes.PackRefunded, player,
            new PackRefunded(pack, count, gems, packVersion), at);
        if (gems > 0)
        {
            Credit(player, gems, GemsCreditedReasons.Refund, at: at);
        }

        return refund;
    }

    public StreamFact Dusted(Guid player, string card, string rarity, int dust, DateTimeOffset? at = null)
    {
        var wallet = Change(player, 0, dust);
        return Add(EconomyFactTopics.EconomyFacts, EconomyFactTypes.CardDusted, player,
            new CardDusted(card, rarity, dust, wallet.Dust, wallet.Version), at);
    }

    public StreamFact Crafted(Guid player, string card, string rarity, int cost, DateTimeOffset? at = null)
    {
        var wallet = Change(player, 0, -cost);
        return Add(EconomyFactTopics.EconomyFacts, EconomyFactTypes.CardCrafted, player,
            new CardCrafted(card, rarity, cost, wallet.Dust, wallet.Version), at);
    }

    /// <summary>A gift held for the player: no wallet change (its gems arrive with the claim).</summary>
    public StreamFact Gift(Guid player, int gems, Guid? giftId = null, DateTimeOffset? at = null) =>
        Add(EconomyFactTopics.EconomyFacts, EconomyFactTypes.GiftSent, player,
            new GiftSent(giftId ?? Guid.NewGuid(), gems, "Sorry for the downtime", "Thanks for playing.", "developers"), at);

    /// <summary>Spec data-retention DR15: a gift never claimed that expired (no wallet change).</summary>
    public StreamFact Expired(Guid player, Guid giftId, int gems, DateTimeOffset sentAt, DateTimeOffset at) =>
        Add(EconomyFactTopics.EconomyFacts, EconomyFactTypes.GiftExpired, player, new GiftExpired(giftId, gems, sentAt, at), at);

    public StreamFact Claim(Guid player, Guid giftId, int gems, DateTimeOffset? at = null) =>
        Credit(player, gems, GemsCreditedReasons.GiftClaim, giftId: giftId, at: at);

    /// <param name="name">The account row's name (spec live-dashboard L17); null as before the change.</param>
    public StreamFact Session(Guid player, long session = 1, DateTimeOffset? at = null, string? name = null) =>
        Add(EconomyFactTopics.EconomyFacts, EconomyFactTypes.PlayerSessionStarted, player, new PlayerSessionStarted(session, name), at);

    /// <summary>A completed tier on challenge.facts (Challenges' fact; the grant is Economy's, <see cref="Grant"/>).</summary>
    public StreamFact Completed(Guid player, string challenge, int tier, int amount, string cycle = "once", int tierCount = 3,
        DateTimeOffset? at = null, Guid? runId = null)
    {
        var when = Next(at);
        return Add(ChallengeFactTopics.ChallengeFacts, ChallengeFactTypes.ChallengeCompleted, player,
            new ChallengeCompleted(challenge, tier, tierCount, cycle, "gems", amount, "standard", 2, when), when, runId ?? Guid.NewGuid());
    }

    /// <summary>Economy's payment of a completed tier (AE12: challenge and tier apart).</summary>
    public StreamFact Grant(Guid player, string challenge, int tier, int amount, string cycle = "once", DateTimeOffset? at = null) =>
        Credit(player, amount, GemsCreditedReasons.ChallengeGrant, challenge, tier, cycle, at: at);

    public static PackCardFact Card(string id, string rarity = "Common", int dust = 0, bool pity = false) =>
        new(id, rarity, dust > 0, dust, pity);
}
