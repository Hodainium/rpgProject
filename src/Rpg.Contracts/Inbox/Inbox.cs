using System.Text.Json.Serialization;

namespace Rpg.Contracts.Inbox;

// Spec player-inbox 3.1 (slice 4e): the Inbox service's read and admin API, reached through the API's InboxProxy. Wire shapes
// only: prompts carry ids and amounts, never prose (the client words them, I6).

/// <summary>A prompt's kind (<c>inbox_prompts.kind</c>): one value in 4e.</summary>
public static class InboxPromptKinds
{
    /// <summary>A completed challenge: a boss's completion mark (4e), a 4j tier.</summary>
    public const string ChallengeReward = "challenge_reward";
}

/// <summary>A mail message's kind (<c>inbox_mail.kind</c>).</summary>
public static class InboxMailKinds
{
    /// <summary>An operator's gift through Economy: its gems are held there until claimed (I4).</summary>
    public const string Gift = "gift";

    /// <summary>Text-only mail from the Inbox's own admin endpoint.</summary>
    public const string Message = "message";
}

/// <summary>A main-menu prompt: a completed challenge. Ids and amounts only; the client words it (I6).</summary>
/// <param name="Tier">The 4j tier reached; null for a boss's mark.</param>
/// <param name="TierCount">The challenge's tier count (4j); null for a boss's mark.</param>
/// <param name="Weekly">The fact's cycle key is an ISO week (<c>2026-W49</c>): "WEEKLY COMPLETED!".</param>
/// <param name="Daily">Spec daily-challenges DC8 (additive): the fact's cycle key is a UTC day (<c>2026-12-13</c>): "DAILY
/// COMPLETED!". Never true together with <paramref name="Weekly"/>.</param>
/// <param name="Gems">Already in the wallet: what this character (or this tier) was paid. A prompt from before spec read-optimization RS24
/// may hold a whole party's sum.</param>
/// <param name="Version">The ack names the version the player saw; a prompt changed since is not acknowledged (optimistic
/// concurrency). 1 for every prompt written since spec read-optimization RS24: nothing changes them.</param>
/// <param name="CharacterId">Spec read-optimization RS24 (additive): the character this reward is for ("Defeat The Lich with Vlad").
/// Null for a 4j tier, and for a prompt from before RS24 that adds up several characters.</param>
public sealed record InboxPromptDto(long Id, string ChallengeId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Tier,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TierCount,
    bool Weekly, int Gems, DateTimeOffset CreatedAt, long Version,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Daily = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CharacterId = null);

/// <summary>A mail message. GiftId and Gems only when gems are attached; ClaimedAt once Economy paid them.</summary>
/// <param name="Gems">0 for text-only mail.</param>
/// <param name="GiftId">The Economy gift to claim (<c>POST /api/v1/economy/gifts/claim</c>); null for text-only mail.</param>
/// <param name="ExpiresAt">Spec data-retention DR15: <c>CreatedAt</c> + <c>Inbox:MailExpiry</c> (30 days). The message is deleted then,
/// read or not, claimed or not; an unclaimed gift can no longer be claimed (Economy answers 1705).</param>
public sealed record InboxMailDto(long Id, string Sender, string Title, string Body, int Gems,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? GiftId,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ReadAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ClaimedAt,
    DateTimeOffset ExpiresAt);

/// <summary>GET /api/v1/inbox/summary (spec read-optimization RS17): the counts the main menu polls, read from one stored row.</summary>
/// <param name="MailWaiting">Mail unread, or with gems not claimed yet: the n of "Inbox (n)".</param>
/// <param name="PromptsWaiting">Prompts not acknowledged: above 0, GET /api/v1/inbox/prompts has them.</param>
/// <param name="Version">Raised by every change to the player's inbox: the prompts are loaded again only when it differs from the
/// one they were last loaded for. 0 for a player who never had any.</param>
public sealed record InboxSummaryResponse(int MailWaiting, int PromptsWaiting, long Version);

/// <summary>GET /api/v1/inbox/prompts (spec read-optimization RS17): the waiting prompts, oldest first, at most 100.</summary>
public sealed record InboxPromptsResponse(IReadOnlyList<InboxPromptDto> Prompts);

/// <summary>
/// GET /api/v1/inbox/mail?limit=&amp;before= (limit 1..100, default 100): newest first, deleted never. A page holds the mail older than
/// <c>before</c> (a mail id; none: the newest), so every message can be reached, past any number of waiting ones.
/// </summary>
/// <param name="Max">The most mail a player keeps (<c>Inbox:MaxMail</c>): the screen's "n / 100".</param>
/// <param name="NextBefore">The <c>before</c> of the next page; null on the last page.</param>
public sealed record InboxMailResponse(IReadOnlyList<InboxMailDto> Mail, int Waiting, int Total, int Max,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NextBefore = null);

/// <summary>POST /api/v1/inbox/mail/read: 1..100 mail ids; foreign or read ids are ignored (204).</summary>
public sealed record InboxIdsRequest(IReadOnlyList<long> Ids);

/// <summary>One prompt to acknowledge, at the version the player saw (<see cref="InboxPromptDto.Version"/>).</summary>
public sealed record InboxPromptAck(long Id, long Version);

/// <summary>
/// POST /api/v1/inbox/prompts/ack: 1..100 prompts. Foreign, acknowledged or since-changed ones are ignored (204): a changed prompt
/// stays waiting.
/// </summary>
public sealed record InboxAckRequest(IReadOnlyList<InboxPromptAck> Prompts);

/// <summary>POST /api/v1/inbox/mail/delete: read and claimed ids (others ignored), or every such mail.</summary>
public sealed record InboxDeleteRequest(IReadOnlyList<long>? Ids = null, bool AllReadAndClaimed = false);

/// <summary>POST /api/v1/admin/inbox/mail (ops-admin): text-only mail (gifts with gems go through Economy, 2.2).</summary>
/// <param name="RequestKey">The send's idempotency key: the same key again sends nothing new (<c>alreadySent</c>).</param>
/// <param name="PlayerIds">1..100 players.</param>
/// <param name="Sender">One of <c>Inbox:Senders</c> (developers, support).</param>
public sealed record InboxMailSendRequest(string RequestKey, IReadOnlyList<Guid> PlayerIds, string Title, string Body,
    string Sender = "developers");

/// <summary>What an admin send did: messages created, and players who had this request's message already.</summary>
public sealed record InboxSendResponse(int Sent, int AlreadySent);
