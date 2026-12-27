using System.Text.Json;
using Rpg.Contracts.Economy;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Inbox;
using Rpg.Contracts.Serialization;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec player-inbox 6 (slice 4e): a golden for every new record (the Inbox's read and admin API, Economy's gift send and claim),
/// the consumer names and kinds pinned. Goldens are written from the records with <c>RPG_WRITE_GOLDENS=1</c> when missing (review,
/// then commit).
/// </summary>
public class InboxContractTests
{
    private static readonly Guid Player = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01");
    private static readonly Guid Other = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a02");
    private static readonly Guid Gift = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a88");
    private static readonly Guid Gift2 = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a89");
    private static readonly DateTimeOffset At = new(2026, 12, 9, 18, 4, 5, 250, TimeSpan.Zero);

    private static InboxPromptDto BossPrompt => new(41, "boss/lich", null, null, true, 75, At, 2);
    private static InboxPromptDto TierPrompt => new(42, "challenge/slime_slayer", 3, 5, false, 120, At, 1);
    private static InboxMailDto GiftMail => new(7, "developers", "Sorry for the downtime", "Thanks for playing.", 50, Gift, At, At, null,
        At.AddDays(30));
    private static InboxMailDto TextMail => new(6, "support", "Your ticket", "We fixed it.", 0, null, At, null, null,
        At.AddDays(30));

    public static TheoryData<string, object> Goldens() => new()
    {
        { "inbox-prompt-boss.json", BossPrompt },
        { "inbox-prompt-character.json", BossPrompt with { Id = 43, Gems = 25, Version = 1, CharacterId = "demo.character.vampire" } },
        { "inbox-prompt-tier.json", TierPrompt },
        { "inbox-prompt-daily.json", TierPrompt with { ChallengeId = "challenge/daily.keys_found", Tier = 1, TierCount = 1, Gems = 100, Daily = true } },
        { "inbox-mail-gift.json", GiftMail },
        { "inbox-mail-claimed.json", GiftMail with { ClaimedAt = At } },
        { "inbox-mail-text.json", TextMail },
        { "inbox-summary-response.json", new InboxSummaryResponse(2, 1, 9) },
        { "inbox-prompts-response.json", new InboxPromptsResponse([BossPrompt, TierPrompt]) },
        { "inbox-mail-response.json", new InboxMailResponse([GiftMail, TextMail], 2, 2, 100) },
        { "inbox-mail-response-page.json", new InboxMailResponse([GiftMail, TextMail], 2, 140, 100, NextBefore: 6) },
        { "inbox-ids-request.json", new InboxIdsRequest([6, 7]) },
        { "inbox-ack-request.json", new InboxAckRequest([new(41, 2), new(42, 1)]) },
        { "inbox-delete-request-ids.json", new InboxDeleteRequest([6]) },
        { "inbox-delete-request-all.json", new InboxDeleteRequest(AllReadAndClaimed: true) },
        { "inbox-mail-send-request.json", new InboxMailSendRequest("patch-1.2", [Player, Other], "Patch 1.2", "New bosses!") },
        { "inbox-send-response.json", new InboxSendResponse(1, 1) },
        { "gift-send-request.json", new GiftSendRequest("downtime-12-09", [Player], 50, "Sorry for the downtime", "Thanks.", "support") },
        { "gift-send-response.json", new GiftSendResponse(1, 0) },
        {
            "gift-claim-request.json",
            new GiftClaimRequest(Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a90"), [Gift, Gift2], 3)
        },
        { "gift-claim-response.json", new GiftClaimResponse([Gift], [Gift2], 50, 175, 19) },
    };

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Record_MatchesGoldenVector_ByteForByte(string file, object record) =>
        Assert.Equal(ReadGolden(file, record), JsonSerializer.Serialize(record, record.GetType(), RpgJson.Options));

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Record_GoldenVector_RoundTrips(string file, object record)
    {
        var parsed = JsonSerializer.Deserialize(ReadGolden(file, record), record.GetType(), RpgJson.Options)!;
        Assert.Equal(ReadGolden(file, record), JsonSerializer.Serialize(parsed, record.GetType(), RpgJson.Options));
    }

    /// <summary>A boss's prompt and text-only mail leave the optional fields out (null is "not there", not a value).</summary>
    [Fact]
    public void OptionalFields_AreOmittedWhenNull()
    {
        var prompt = JsonSerializer.Serialize(BossPrompt, RpgJson.Options);
        Assert.DoesNotContain("tier", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("daily", prompt, StringComparison.Ordinal);   // daily-challenges DC8: older goldens byte-identical
        Assert.DoesNotContain("characterId", prompt, StringComparison.Ordinal);   // read-optimization RS24: a prompt from before it
        var mail = JsonSerializer.Serialize(TextMail, RpgJson.Options);
        Assert.DoesNotContain("giftId", mail, StringComparison.Ordinal);
        Assert.DoesNotContain("readAt", mail, StringComparison.Ordinal);
        Assert.DoesNotContain("claimedAt", mail, StringComparison.Ordinal);
    }

    [Fact]
    public void TheNames_ArePinned()
    {
        Assert.Equal(("rpg-inbox-economy", "rpg-inbox-challenges", "inbox.dlq"),
            (InboxConsumers.EconomyGroup, InboxConsumers.ChallengesGroup, InboxConsumers.DeadLetter));
        Assert.Equal("challenge_reward", InboxPromptKinds.ChallengeReward);
        Assert.Equal(("gift", "message"), (InboxMailKinds.Gift, InboxMailKinds.Message));
        Assert.Equal((1701, 1702, 1703, 1704, 1705), (Rpg.Contracts.Api.V1.ApiErrors.InboxRequestInvalid,
            Rpg.Contracts.Api.V1.ApiErrors.InboxSendInvalid, Rpg.Contracts.Api.V1.ApiErrors.GiftInvalid,
            Rpg.Contracts.Api.V1.ApiErrors.ClaimsPaused, Rpg.Contracts.Api.V1.ApiErrors.GiftExpired));
    }

    private static string ReadGolden(string name, object record) => FactContractTests.ReadGolden(name, record);
}
