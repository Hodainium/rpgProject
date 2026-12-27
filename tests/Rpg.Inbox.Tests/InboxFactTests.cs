using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Contracts.Facts;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Retention;
using Rpg.Inbox.Tests.Infrastructure;
using static Rpg.Inbox.Tests.Infrastructure.EconomyFactsTopic;

namespace Rpg.Inbox.Tests;

/// <summary>
/// Spec player-inbox 2.1 (slice 4e): what each economy fact makes, through the handler alone (the consumer has its own tests):
/// a completion mark makes or adds to a prompt (I7, F7), a gift makes mail, its claim marks it claimed (F14 in either order),
/// everything else is ignored; a fact is handled once (F1) and nothing from before the cutover counts (F13).
/// </summary>
[Collection(StackCollection.Name)]
public class InboxFactTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<InboxFactory> MigratedAsync(StackFixture stack)
    {
        var factory = await InboxFactory.CreateAsync(stack);
        await factory.MigrateAsync();
        return factory;
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("2026-W49", true)]
    [InlineData("2026-W49.r1", true)]
    [InlineData("2026-W49.p2", true)]
    [InlineData("2026-12-09", false)]
    [InlineData("mark", false)]
    public void IsWeekly_ReadsTheCycleKey(string? key, bool weekly) => Assert.Equal(weekly, InboxFactsHandler.IsWeekly(key));

    /// <summary>Spec daily-challenges 3.5: a day cycle key is daily; never a week, a reset week, <c>once</c> or a mark.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("2026-12-13", true)]
    [InlineData("2026-W50", false)]
    [InlineData("2026-W49.r1", false)]
    [InlineData("once", false)]
    [InlineData("2026-12-13.r1", false)]
    [InlineData("2026-12-1", false)]
    public void IsDaily_ReadsTheCycleKey(string? key, bool daily)
    {
        Assert.Equal(daily, InboxFactsHandler.IsDaily(key));
        Assert.False(InboxFactsHandler.IsDaily(key) && InboxFactsHandler.IsWeekly(key));
    }

    /// <summary>2.1: the first mark of a battle makes the prompt; a weekly cycle key makes it weekly.</summary>
    [Fact]
    public async Task CompletionMark_MakesAPrompt()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player("mark-" + Guid.NewGuid().ToString("N"));

        var results = await factory.HandleAsync(Mark(player, "b1", "boss.lich", 30), Mark(player, "b2", "weekly.three", 50, "2026-W49"));

        Assert.Equal([InboxResults.Prompt, InboxResults.Prompt], results);
        var summary = await client.GetInboxSummaryAsync(Ct);
        Assert.Equal(2, summary.Prompts.Count);
        Assert.Equal(("boss.lich", 30, false), (summary.Prompts[0].ChallengeId, summary.Prompts[0].Gems, summary.Prompts[0].Weekly));
        Assert.Equal(("weekly.three", 50, true), (summary.Prompts[1].ChallengeId, summary.Prompts[1].Gems, summary.Prompts[1].Weekly));
        Assert.Null(summary.Prompts[0].Tier);
    }

    /// <summary>F1 (acceptance 1): the same fact twice, in one batch or two: one prompt, its gems counted once; one mail.</summary>
    [Fact]
    public async Task DuplicateFact_OnePromptOrMail()
    {
        await using var factory = await MigratedAsync(stack);
        var player = Guid.NewGuid();
        var mark = Mark(player, "b1", "boss.lich", 30);
        var gift = Gift(player, Guid.NewGuid(), 25);

        var first = await factory.HandleAsync(mark, mark, gift);
        var second = await factory.HandleAsync(mark, gift);

        Assert.Equal([InboxResults.Prompt, InboxResults.Duplicate, InboxResults.Mail], first);
        Assert.Equal([InboxResults.Duplicate, InboxResults.Duplicate], second);
        Assert.Equal(30, await factory.ScalarAsync<int>("SELECT gems FROM inbox_prompts WHERE player_id = $1", player));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_mail WHERE player_id = $1", player));
    }

    /// <summary>
    /// RS24 (spec read-optimization), I7: a party of four with one mark already earned is paid three times: three prompts, each with
    /// its character and gems, whether the facts come in one batch or split over two, and the same ones after a repeat.
    /// </summary>
    [Theory]
    [InlineData(3)]
    [InlineData(1)]
    public async Task APartysMarks_OnePromptEach(int firstBatch)
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player("party-" + Guid.NewGuid().ToString("N"));
        FactMessage[] marks =
        [
            Mark(player, "b1", "boss.lich", 30, character: "warrior"), Mark(player, "b1", "boss.lich", 30, character: "cleric"),
            Mark(player, "b1", "boss.lich", 20, character: "vampire"),
        ];

        await factory.HandleAsync(marks[..firstBatch]);
        await factory.HandleAsync(marks[firstBatch..]);
        var repeated = await factory.HandleAsync(marks);

        Assert.All(repeated, result => Assert.Equal(InboxResults.Duplicate, result));
        var prompts = (await client.GetInboxSummaryAsync(Ct)).Prompts;
        Assert.Equal([("warrior", 30, 1L), ("cleric", 30, 1L), ("vampire", 20, 1L)],
            prompts.Select(p => (p.CharacterId!, p.Gems, p.Version)));
        Assert.All(prompts, p => Assert.Equal("boss.lich", p.ChallengeId));
    }

    /// <summary>F7, F23 (RS24): a later mark of the battle makes a prompt of its own; an acknowledged one stays acknowledged.</summary>
    [Fact]
    public async Task ALateMark_LeavesAnAcknowledgedPromptAlone()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player("late-" + Guid.NewGuid().ToString("N"));
        await factory.HandleAsync(Mark(player, "b1", "boss.lich", 30));
        var shown = Assert.Single((await client.GetInboxSummaryAsync(Ct)).Prompts);

        var results = await factory.HandleAsync(Mark(player, "b1", "boss.lich", 20, character: "cleric"));   // before the OK
        await client.AckInboxPromptsAsync(new([new(shown.Id, shown.Version)]), Ct);

        Assert.Equal([InboxResults.Prompt], results);
        var waiting = Assert.Single((await client.GetInboxSummaryAsync(Ct)).Prompts);
        Assert.Equal(("cleric", 20), (waiting.CharacterId, waiting.Gems));
        Assert.NotEqual(shown.Id, waiting.Id);
    }

    /// <summary>
    /// RS24: a prompt from before it that adds up several characters keeps its total and names none; one that counts a single
    /// character names it. A stale ack (optimistic concurrency) still leaves a prompt waiting.
    /// </summary>
    [Fact]
    public async Task AnOldSummedPrompt_KeepsItsTotal()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player("old-" + Guid.NewGuid().ToString("N"));
        await factory.ExecuteAsync($"""
            INSERT INTO inbox_prompts (player_id, kind, challenge_id, weekly, gems, source_key, created_at, characters, version)
            VALUES ('{player}', 'challenge_reward', 'boss.lich', false, 75, 'mark:b1:boss.lich', now(), ARRAY['warrior','cleric','vampire'], 3),
                   ('{player}', 'challenge_reward', 'boss.rat', false, 10, 'mark:b2:boss.rat', now(), ARRAY['warrior'], 1)
            """);

        var prompts = (await client.GetInboxSummaryAsync(Ct)).Prompts;

        Assert.Equal([(75, null), (10, "warrior")], prompts.Select(p => (p.Gems, p.CharacterId)));
        await client.AckInboxPromptsAsync(new([new(prompts[0].Id, 2), new(prompts[1].Id, 1)]), Ct);
        Assert.Equal(prompts[0].Id, Assert.Single((await client.GetInboxSummaryAsync(Ct)).Prompts).Id);
    }

    /// <summary>
    /// Spec 2.1 (what a rebuild restores): an empty Inbox database reading economy.facts from the start ends with every gift's mail
    /// in its claim state (a claimed gift stays claimed) and no prompt from before its cutover. Text mail and read and delete
    /// state are the Inbox's own and are not restored: its database is backed up, not rebuilt.
    /// </summary>
    [Fact]
    public async Task ARebuiltDatabase_KeepsClaimedGiftsClaimed()
    {
        var player = Guid.NewGuid();
        Guid claimed = Guid.NewGuid(), held = Guid.NewGuid();
        var history = new[]
        {
            Mark(player, "b1", "boss.lich", 30),
            Gift(player, claimed, 25, "claimed one"),
            Gift(player, held, 10, "held one"),
            Claim(player, claimed, 25),
        };
        await using (var first = await MigratedAsync(stack))
        {
            await first.HandleAsync(history);
        }

        await using var rebuilt = await MigratedAsync(stack);   // a new, empty database: its cutover is now
        var replayed = history.Select(f => f with
        {
            Headers = f.Headers.Select(h => h.Key == FactTopics.OccurredAtHeader
                ? new KeyValuePair<string, byte[]>(h.Key, System.Text.Encoding.UTF8.GetBytes(
                    DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture)))
                : h).ToList(),
        }).ToArray();

        var results = await rebuilt.HandleAsync(replayed);

        Assert.Equal([InboxResults.BeforeCutover, InboxResults.Mail, InboxResults.Mail, InboxResults.Claimed], results);
        Assert.True(await rebuilt.ScalarAsync<bool>("SELECT claimed_at IS NOT NULL FROM inbox_mail WHERE gift_id = $1", claimed));
        Assert.True(await rebuilt.ScalarAsync<bool>("SELECT claimed_at IS NULL FROM inbox_mail WHERE gift_id = $1", held));
        Assert.Equal(0L, await rebuilt.ScalarAsync<long>("SELECT count(*) FROM inbox_prompts"));
    }

    /// <summary>
    /// F26, I7: the prompt is idempotent by its own data. A mark handled again after the retention pass removed its processed row
    /// (an offset reset, a replayed topic) adds nothing, because its key names its character; another character's mark makes a
    /// prompt of its own. (Direct calls carry no watermark; the watermark's own test is InboxWatermarkTests.)
    /// </summary>
    [Fact]
    public async Task AMarkReplayedAfterTheSweep_AddsNothing()
    {
        await using var factory = await MigratedAsync(stack);
        var player = Guid.NewGuid();
        var warrior = Mark(player, "b1", "boss.lich", 30);
        await factory.HandleAsync(warrior);
        await factory.ExecuteAsync("UPDATE inbox_processed_events SET processed_at = now() - interval '8 days'");
        var pass = await factory.Services.GetRequiredService<RetentionHost>().RunPassAsync(Ct);

        var replayed = await factory.HandleAsync(warrior, Mark(player, "b1", "boss.lich", 25, character: "cleric"));

        Assert.Equal(1, pass.Count("processed_events", RetentionResults.Deleted));
        Assert.Equal([InboxResults.Duplicate, InboxResults.Prompt], replayed);
        Assert.Equal(2L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_prompts WHERE player_id = $1 AND version = 1", player));
        Assert.Equal(55L, await factory.ScalarAsync<long>("SELECT sum(gems) FROM inbox_prompts WHERE player_id = $1", player));
    }

    /// <summary>2.1: refunds, admin grants, challenge grants and the other economy facts make nothing.</summary>
    [Fact]
    public async Task OtherFacts_AreIgnored()
    {
        await using var factory = await MigratedAsync(stack);
        var player = Guid.NewGuid();

        var results = await factory.HandleAsync(
            Credit(player, GemsCreditedReasons.Refund, 10),
            Credit(player, GemsCreditedReasons.AdminGrant, 10),
            Credit(player, GemsCreditedReasons.ChallengeGrant, 10),
            Message(EconomyFactTypes.CardDusted, player, new { cardId = "item.k1" }),
            Message("SomethingNewer", player, new { x = 1 }));

        Assert.All(results, r => Assert.Equal(InboxResults.Ignored, r));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_prompts"));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_mail"));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_processed_events"));
    }

    /// <summary>2.1: a gift makes unread, unclaimed mail; its claim marks it claimed and read.</summary>
    [Fact]
    public async Task Gift_MakesMail_AndItsClaimMarksItClaimed()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player("gift-" + Guid.NewGuid().ToString("N"));
        var giftId = Guid.NewGuid();

        await factory.HandleAsync(Gift(player, giftId, 25, "Sorry for the outage"));
        var waiting = await client.GetInboxMailAsync(ct: Ct);
        var mail = Assert.Single(waiting.Mail);
        Assert.Equal(("Sorry for the outage", 25, giftId, (DateTimeOffset?)null, (DateTimeOffset?)null),
            (mail.Title, mail.Gems, mail.GiftId, mail.ReadAt, mail.ClaimedAt));
        Assert.Equal((1, 1, 100), (waiting.Waiting, waiting.Total, waiting.Max));

        Assert.Equal([InboxResults.Claimed], await factory.HandleAsync(Claim(player, giftId, 25)));

        var claimed = Assert.Single((await client.GetInboxMailAsync(ct: Ct)).Mail);
        Assert.NotNull(claimed.ClaimedAt);
        Assert.NotNull(claimed.ReadAt);
        Assert.Equal(0, (await client.GetInboxSummaryAsync(Ct)).MailWaiting);
    }

    /// <summary>F14: a claim handled before its gift (the gift was parked and redriven later): the mail arrives claimed.</summary>
    [Fact]
    public async Task ClaimBeforeMail_MailArrivesClaimed()
    {
        await using var factory = await MigratedAsync(stack);
        var player = Guid.NewGuid();
        var giftId = Guid.NewGuid();

        await factory.HandleAsync(Claim(player, giftId, 25));
        await factory.HandleAsync(Gift(player, giftId, 25));

        Assert.True(await factory.ScalarAsync<bool>(
            "SELECT claimed_at IS NOT NULL AND read_at IS NOT NULL FROM inbox_mail WHERE gift_id = $1", giftId));
    }

    /// <summary>
    /// F13, I8: completion marks from before the cutover make nothing and leave no processed rows, an odd one included (skipped,
    /// never parked). Review: a gift from before the cutover still makes its mail, or its held gems could never be claimed.
    /// </summary>
    [Fact]
    public async Task BeforeCutover_MakesNothing()
    {
        await using var factory = await MigratedAsync(stack);
        var player = Guid.NewGuid();
        var before = DateTimeOffset.UtcNow.AddDays(-3);
        var oddMark = Message(EconomyFactTypes.GemsCredited, player,
            new GemsCredited(5, 5, GemsCreditedReasons.CompletionMark, "boss.lich", null, null, null, 1, 1), occurredAt: before);
        var giftId = Guid.NewGuid();

        var results = await factory.HandleAsync(Mark(player, "b1", "boss.lich", 30, occurredAt: before), oddMark,
            Gift(player, giftId, 25, occurredAt: before));

        Assert.Equal([InboxResults.BeforeCutover, InboxResults.BeforeCutover, InboxResults.Mail], results);
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_prompts"));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_mail WHERE gift_id = $1", giftId));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_processed_events"));
    }

    /// <summary>Unreadable facts throw what the host parks, and write nothing (the batch rolls back).</summary>
    [Theory]
    [InlineData("version")]
    [InlineData("no-gift-id")]
    [InlineData("no-battle")]
    [InlineData("no-type-header")]
    [InlineData("not-json")]
    public async Task UnreadableFacts_AreForTheHostToPark(string how)
    {
        await using var factory = await MigratedAsync(stack);
        var player = Guid.NewGuid();
        var fact = how switch
        {
            "version" => Message(EconomyFactTypes.GiftSent, player, new GiftSent(Guid.NewGuid(), 5, "t", "b", "developers"),
                schemaVersion: 2),
            "no-gift-id" => Credit(player, GemsCreditedReasons.GiftClaim, 5),
            "no-battle" => Message(EconomyFactTypes.GemsCredited, player,
                new GemsCredited(5, 5, GemsCreditedReasons.CompletionMark, "boss.lich", null, null, null, 1, 1)),
            "no-type-header" => Mark(player, "b1", "boss.lich", 5) is var m
                ? m with { Headers = m.Headers.Where(h => h.Key != FactTopics.TypeHeader).ToList() }
                : null!,
            _ => Mark(player, "b1", "boss.lich", 5) with { Value = "{not json"u8.ToArray() },
        };

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => factory.HandleAsync(Mark(player, "b0", "boss.lich", 5), fact));

        Assert.True(thrown is PoisonFactException or System.Text.Json.JsonException or NotSupportedException,
            $"{thrown.GetType().Name} is not parked by the host");
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_prompts"));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_processed_events"));
    }

    /// <summary>A field this consumer does not know (a newer producer's addition in v1) is read past.</summary>
    [Fact]
    public async Task AnUnknownField_IsReadPast()
    {
        await using var factory = await MigratedAsync(stack);
        var player = Guid.NewGuid();
        var mark = Mark(player, "b1", "boss.lich", 30);
        var json = JsonNode.Parse(mark.Value)!;
        json["payload"]!["somethingNew"] = 7;

        var results = await factory.HandleAsync(mark with { Value = System.Text.Encoding.UTF8.GetBytes(json.ToJsonString()) });

        Assert.Equal([InboxResults.Prompt], results);
    }
}
