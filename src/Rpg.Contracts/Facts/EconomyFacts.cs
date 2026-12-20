namespace Rpg.Contracts.Facts;

/// <summary>
/// Economy's fact topic (spec economy-split E15, 3.4, 3.7): what changed in an account, published by Economy through its own
/// outbox in the transaction of each change. Keyed by the account (player id); kept forever, or 30 days where the data lake archives it. No consumer in slice 4h (the Inbox in
/// 4e, Analytics' economy figures in 4k). Unprefixed: <c>Kafka:TopicPrefix</c> is added by the sink. The headers are the run
/// facts' (<see cref="FactTopics"/>), and the envelope is <see cref="FactEnvelope{T}"/> with <c>RunId</c> = <see cref="Guid.Empty"/>
/// for a fact that is not about a run. A rename breaks the deployed consumers, so the golden test pins every string.
/// </summary>
public static class EconomyFactTopics
{
    public const string EconomyFacts = "economy.facts";
}

/// <summary>Every economy fact type, by name: a small fixed set, so it is also a metric label.</summary>
public static class EconomyFactTypes
{
    public const string GemsCredited = "GemsCredited";
    public const string PackBought = "PackBought";
    public const string PackOpened = "PackOpened";
    public const string PackRefunded = "PackRefunded";
    public const string CardDusted = "CardDusted";
    public const string CardCrafted = "CardCrafted";
    public const string PlayerSessionStarted = "PlayerSessionStarted";

    /// <summary>An operator's gift held for a player (spec player-inbox 2.2).</summary>
    public const string GiftSent = "GiftSent";

    /// <summary>A held gift that was never claimed reached its expiry (spec data-retention DR15).</summary>
    public const string GiftExpired = "GiftExpired";

    public static readonly IReadOnlyList<string> All =
        [GemsCredited, PackBought, PackOpened, PackRefunded, CardDusted, CardCrafted, PlayerSessionStarted, GiftSent, GiftExpired];
}

/// <summary>Why gems were credited (<see cref="GemsCredited.Reason"/>): a small fixed set.</summary>
public static class GemsCreditedReasons
{
    /// <summary>A verified battle reached a challenge (a completion mark, spec economy-challenges).</summary>
    public const string CompletionMark = "completion_mark";

    /// <summary>A challenge's grant (spec challenges, 4j; not written before it).</summary>
    public const string ChallengeGrant = "challenge_grant";

    /// <summary>Unopened packs of a type retired with a refund were paid back (spec pack-shop 2.5).</summary>
    public const string Refund = "refund";

    /// <summary>The Development-only admin gem grant (spec economy-split PR 4b); never in a deployment.</summary>
    public const string AdminGrant = "admin_grant";

    /// <summary>A held gift claimed by its player (spec player-inbox 2.3); the fact carries its <c>GiftId</c>.</summary>
    public const string GiftClaim = "gift_claim";
}

/// <summary>v1. Gems added to the wallet.</summary>
/// <param name="BalanceAfter">The wallet's gems after this credit, in the same transaction.</param>
/// <param name="Reason">A <see cref="GemsCreditedReasons"/> value.</param>
/// <param name="ChallengeId">The challenge paid (completion marks and challenge grants; for a grant the plain challenge id, its tier in
/// <paramref name="Tier"/>, spec analytics-economy AE12).</param>
/// <param name="CharacterId">The party character the mark is for (completion marks only).</param>
/// <param name="BattleId">The verified battle that paid (completion marks only); the envelope's <c>RunId</c> is its run.</param>
/// <param name="CycleKey">The reward cycle the mark belongs to (completion marks only).</param>
/// <param name="RuleVersion">The reward rule's version that set the amount (completion marks only).</param>
/// <param name="AccountVersion">The account's version after this change (<c>wallets.account_version</c>, one up on every wallet change):
/// every <c>*After</c> field is "as of this version", so a consumer drops a fact older than the newest it has seen (a redriven fact
/// arrives after newer ones, spec economy-split PR 5).</param>
/// <param name="GiftId">The gift claimed (reason <c>gift_claim</c> only, spec player-inbox 3.2): additive and omitted when null, so
/// every other credit's JSON is what it was (schema v1, BACKWARD compatible).</param>
/// <param name="Tier">The challenge tier paid (reason <c>challenge_grant</c> only, spec analytics-economy AE12); with it,
/// <paramref name="ChallengeId"/> is the plain challenge id. Additive and omitted when null, as <paramref name="GiftId"/>.</param>
public sealed record GemsCredited(int Amount, long BalanceAfter, string Reason, string? ChallengeId, string? CharacterId,
    string? BattleId, string? CycleKey, int? RuleVersion, long AccountVersion,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? GiftId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? Tier = null);

/// <summary>v1. Packs bought with gems (spec pack-shop 2.1).</summary>
/// <param name="PriceEach">The price of one pack, of the type's version on sale.</param>
/// <param name="PackVersion">The type's version on sale that was bought.</param>
/// <param name="GemsAfter">The wallet's gems after the buy.</param>
/// <param name="AccountVersion">The account's version after this change (<c>wallets.account_version</c>, one up on every wallet change):
/// every <c>*After</c> field is "as of this version", so a consumer drops a fact older than the newest it has seen (a redriven fact
/// arrives after newer ones, spec economy-split PR 5).</param>
public sealed record PackBought(string PackId, int PackVersion, int Count, int PriceEach, long GemsAfter, long AccountVersion);

/// <summary>v1. One owned pack opened (spec card-collection 2.2, pack-shop 2.2).</summary>
/// <param name="OpeningId">The opening's row in <c>pack_openings</c> (its draw seed and catalog version, for an audit).</param>
/// <param name="PackVersion">The type's version the pack was opened with.</param>
/// <param name="Cards">The cards drawn, in draw order.</param>
/// <param name="DustAfter">The wallet's dust after the open (duplicates turn into dust).</param>
/// <param name="AccountVersion">The account's version after this change (<c>wallets.account_version</c>, one up on every wallet change):
/// every <c>*After</c> field is "as of this version", so a consumer drops a fact older than the newest it has seen (a redriven fact
/// arrives after newer ones, spec economy-split PR 5).</param>
public sealed record PackOpened(Guid OpeningId, string PackId, int PackVersion, IReadOnlyList<PackCardFact> Cards, long DustAfter,
    long AccountVersion);

/// <summary>One card of a <see cref="PackOpened"/>.</summary>
/// <param name="AutoDusted">A duplicate: the account owned it already, so it was turned into <paramref name="DustGained"/> dust.</param>
/// <param name="Pity">Forced by a pity timer.</param>
public sealed record PackCardFact(string CardId, string Rarity, bool AutoDusted, int DustGained, bool Pity);

/// <summary>
/// v1. Unopened packs of a type retired with a refund taken back (spec pack-shop 2.5). The gems, when there are any, come with a
/// <see cref="GemsCredited"/> (reason <c>refund</c>) of the same change.
/// </summary>
/// <param name="Count">The packs taken back.</param>
/// <param name="Gems">The gems paid back for them (0 for packs that cost nothing).</param>
/// <param name="PackVersion">The retirement version the refund belongs to.</param>
public sealed record PackRefunded(string PackId, int Count, int Gems, int PackVersion);

/// <summary>v1. An owned card turned into dust (spec card-collection 2.3).</summary>
/// <param name="AccountVersion">The account's version after this change (<c>wallets.account_version</c>, one up on every wallet change):
/// every <c>*After</c> field is "as of this version", so a consumer drops a fact older than the newest it has seen (a redriven fact
/// arrives after newer ones, spec economy-split PR 5).</param>
public sealed record CardDusted(string CardId, string Rarity, int Dust, long DustAfter, long AccountVersion);

/// <summary>v1. A card crafted with dust (spec card-collection 2.4).</summary>
/// <param name="AccountVersion">The account's version after this change (<c>wallets.account_version</c>, one up on every wallet change):
/// every <c>*After</c> field is "as of this version", so a consumer drops a fact older than the newest it has seen (a redriven fact
/// arrives after newer ones, spec economy-split PR 5).</param>
public sealed record CardCrafted(string CardId, string Rarity, int Cost, long DustAfter, long AccountVersion);

/// <summary>v1. An account session started (spec account-session 2.1): every older session is fenced from now on.</summary>
/// <param name="DisplayName">The player's <c>preferred_username</c> as Economy's account row holds it (spec live-dashboard L17, added
/// 2026-12): additive and omitted when null, so a fact without it reads as before (schema v1, BACKWARD compatible); null in facts
/// written before the change.</param>
public sealed record PlayerSessionStarted(long Session,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? DisplayName = null);

/// <summary>
/// v1. An operator sent a player a gift (spec player-inbox 2.2); its gems are held by Economy until the player claims them (a
/// <see cref="GemsCredited"/> with reason <c>gift_claim</c> and this <paramref name="GiftId"/>). No wallet change, so no account
/// version: the Inbox turns it into mail.
/// </summary>
public sealed record GiftSent(Guid GiftId, int Gems, string Title, string Body, string Sender);

/// <summary>
/// v1. A gift never claimed reached <c>Economy:GiftExpiry</c> (spec data-retention DR15): it can no longer be claimed and its gems
/// were never paid. Written once per gift by Economy's <c>gift_expiry</c> retention rule (id <c>gift-expired:{giftId}</c>), keyed by
/// the player as <see cref="GiftSent"/>. The rule may run up to one interval after the expiry: <paramref name="ExpiredAt"/> is when
/// it ran; the claim is refused from <paramref name="SentAt"/> + the expiry whether or not this fact exists yet.
/// </summary>
public sealed record GiftExpired(Guid GiftId, int Gems, DateTimeOffset SentAt, DateTimeOffset ExpiredAt);
