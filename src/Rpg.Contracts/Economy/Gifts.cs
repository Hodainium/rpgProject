namespace Rpg.Contracts.Economy;

// Spec player-inbox 3.2 (slice 4e): gifts, Economy's held gems an operator sends and the player claims (I4, I5).

/// <summary>
/// POST /api/v1/admin/economy/gifts (economy-admin, through the API's EconomyProxy): holds a gift for each player, in one
/// transaction with a <c>GiftSent</c> fact each. No wallet changes: the gems are held until the player claims them.
/// </summary>
/// <param name="RequestKey">The send's idempotency key: a player who has this request's gift already is <c>alreadySent</c>.</param>
/// <param name="PlayerIds">1..100 players.</param>
/// <param name="Gems">1..<c>EconomyGrants:MaxAmount</c>.</param>
/// <param name="Sender">One of <c>EconomyGifts:Senders</c> (developers, support).</param>
public sealed record GiftSendRequest(string RequestKey, IReadOnlyList<Guid> PlayerIds, int Gems, string Title, string Body,
    string Sender = "developers");

public sealed record GiftSendResponse(int Sent, int AlreadySent);

/// <summary>
/// POST /api/v1/economy/gifts/claim (player): pays the caller's unclaimed gifts among <paramref name="GiftIds"/> (1..100). An
/// account action like the card actions (spec card-ui 2.5, account-session): the request key replays a stored answer, the session
/// is fenced (1412), the account lock is held. A gift that is not the caller's is reported as already claimed.
/// </summary>
public sealed record GiftClaimRequest(Guid RequestKey, IReadOnlyList<Guid> GiftIds, long? Session);

/// <param name="Claimed">Paid by this request.</param>
/// <param name="AlreadyClaimed">Claimed before, or not the caller's (never revealed as someone else's).</param>
/// <param name="Gems">The gems this request paid.</param>
/// <param name="Balance">The wallet's gems after it.</param>
/// <param name="AccountVersion">The account's version after it (spec account-session 3.1: every account action returns it).</param>
public sealed record GiftClaimResponse(IReadOnlyList<Guid> Claimed, IReadOnlyList<Guid> AlreadyClaimed, int Gems, long Balance,
    long AccountVersion);
