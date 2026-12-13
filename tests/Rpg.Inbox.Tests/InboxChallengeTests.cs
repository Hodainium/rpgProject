using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Contracts.Facts;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Inbox.Tests.Infrastructure;
using static Rpg.Inbox.Tests.Infrastructure.EconomyFactsTopic;

namespace Rpg.Inbox.Tests;

/// <summary>
/// Spec challenges 2.5, J11 (slice 4j): the Inbox's second group, rpg-inbox-challenges on challenge.facts. A completed tier is one
/// prompt (kind challenge_reward, its tier, tier count, weekly and gems), once; nothing from before the cutover; Economy's
/// challenge_grant credit makes nothing (the prompt is the ChallengeCompleted's).
/// </summary>
[Collection(StackCollection.Name)]
public class InboxChallengeTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FactMessage Completed(Guid player, int tier, int tierCount, string cycle, int gems, Guid? eventId = null,
        DateTimeOffset? occurredAt = null, string challenge = "slime_slayer") =>
        Message(ChallengeFactTypes.ChallengeCompleted, player,
            new ChallengeCompleted(challenge, tier, tierCount, cycle, "gems", gems, "standard", 1, occurredAt ?? DateTimeOffset.UtcNow),
            eventId, occurredAt: occurredAt) with { Name = ChallengeFactTopics.ChallengeFacts };

    private static async Task<InboxFactory> MigratedAsync(StackFixture stack)
    {
        var factory = await InboxFactory.CreateAsync(stack);
        await factory.MigrateAsync();
        return factory;
    }

    [Fact]
    public async Task ACompletedTier_MakesAPrompt()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player("tier-" + Guid.NewGuid().ToString("N"));
        var handler = factory.Services.GetRequiredService<InboxChallengeFactsHandler>();

        var results = await handler.HandleBatchAsync([Completed(player, 2, 3, "once", 100), Completed(player, 1, 1, "2026-W50", 150, challenge: "weekly_kills")], Ct);

        Assert.Equal([InboxResults.Prompt, InboxResults.Prompt], results);
        var prompts = (await client.GetInboxSummaryAsync(Ct)).Prompts;
        Assert.Equal([("slime_slayer", 2, 3, false, 100), ("weekly_kills", 1, 1, true, 150)],
            prompts.Select(p => (p.ChallengeId, p.Tier!.Value, p.TierCount!.Value, p.Weekly, p.Gems)));
        Assert.Equal(2L, await factory.ScalarAsync<long>(
            "SELECT count(*) FROM inbox_processed_events WHERE group_name = $1", InboxConsumers.ChallengesGroup));
        Assert.Equal(2L, await factory.ScalarAsync<long>(
            "SELECT count(*) FROM inbox_prompts WHERE kind = 'challenge_reward' AND source_key LIKE 'challenge:%'"));
    }

    /// <summary>Spec daily-challenges DC8: a daily completion (its cycle key a day) makes a prompt with daily true and weekly false.</summary>
    [Fact]
    public async Task ADailyCompletion_MakesADailyPrompt()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player("daily-" + Guid.NewGuid().ToString("N"));
        var handler = factory.Services.GetRequiredService<InboxChallengeFactsHandler>();

        Assert.Equal([InboxResults.Prompt, InboxResults.Prompt], await handler.HandleBatchAsync(
            [Completed(player, 1, 1, "2026-12-13", 100, challenge: "daily.keys_found"), Completed(player, 1, 1, "2026-W50", 150, challenge: "weekly_kills")],
            Ct));

        var prompts = (await client.GetInboxSummaryAsync(Ct)).Prompts;
        Assert.Equal([("daily.keys_found", true, false, 100), ("weekly_kills", false, true, 150)],
            prompts.Select(p => (p.ChallengeId, p.Daily, p.Weekly, p.Gems)));
    }

    /// <summary>F1: the same completion twice, or again after its processed row is gone: one prompt (its source key holds).</summary>
    [Fact]
    public async Task ACompletion_IsOnePrompt_Once()
    {
        await using var factory = await MigratedAsync(stack);
        var handler = factory.Services.GetRequiredService<InboxChallengeFactsHandler>();
        var player = Guid.NewGuid();
        var fact = Completed(player, 1, 3, "once", 100);

        Assert.Equal([InboxResults.Prompt, InboxResults.Duplicate], await handler.HandleBatchAsync([fact, fact], Ct));
        await factory.ExecuteAsync("DELETE FROM inbox_processed_events");
        Assert.Equal([InboxResults.Duplicate], await handler.HandleBatchAsync([fact], Ct));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_prompts WHERE player_id = $1", player));
    }

    /// <summary>J10: a completion from before the Inbox's cutover makes nothing; Economy's challenge_grant credit is never a prompt.</summary>
    [Fact]
    public async Task BeforeCutover_AndTheGrantsCredit_MakeNothing()
    {
        await using var factory = await MigratedAsync(stack);
        var player = Guid.NewGuid();
        var grantCredit = Message(EconomyFactTypes.GemsCredited, player,
            new GemsCredited(100, 100, GemsCreditedReasons.ChallengeGrant, "slime_slayer/t1", null, null, "once", null, 2));

        var results = await factory.Services.GetRequiredService<InboxChallengeFactsHandler>()
            .HandleBatchAsync([Completed(player, 1, 3, "once", 100, occurredAt: DateTimeOffset.UtcNow.AddDays(-3))], Ct);
        var economy = await factory.HandleAsync(grantCredit);

        Assert.Equal([InboxResults.BeforeCutover], results);
        Assert.Equal([InboxResults.Ignored], economy);
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_prompts"));
    }

    /// <summary>2.5, 3.6: the group reads challenge.facts on a real broker, apart from the economy group.</summary>
    [Fact]
    public async Task TheChallengeGroup_ReadsChallengeFacts()
    {
        await using var factory = await InboxFactory.CreateAsync(stack, new Dictionary<string, string?> { ["Inbox:ConsumerEnabled"] = "true" },
            topics: true);
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = factory.KafkaBootstrap }).Build())
        {
            await admin.CreateTopicsAsync([
                new TopicSpecification { Name = factory.Prefix + ChallengeFactTopics.ChallengeFacts, NumPartitions = 2, ReplicationFactor = 1 },
            ]);
        }

        await factory.MigrateAsync();
        var player = Guid.NewGuid();
        await ProduceAsync(factory.KafkaBootstrap, factory.Prefix, [Completed(player, 1, 3, "once", 100), Mark(player, "b1", "boss.lich", 30)]);

        await Eventually.TrueAsync(async () => await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_prompts WHERE player_id = $1", player) == 2,
            "both groups made their prompt");
        Assert.Equal(1L, await factory.ScalarAsync<long>(
            "SELECT count(*) FROM inbox_processed_events WHERE group_name = $1", InboxConsumers.ChallengesGroup));
    }
}
