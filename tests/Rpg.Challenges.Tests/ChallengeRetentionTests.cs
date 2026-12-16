using Microsoft.Extensions.DependencyInjection;
using Rpg.Challenges.Tests.Infrastructure;
using Rpg.Contracts.Challenges;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Retention;
using static Rpg.Challenges.Tests.Infrastructure.RunFacts;

namespace Rpg.Challenges.Tests;

/// <summary>
/// Spec data-retention DR7 (hard close), DR5, DR6, 6.3: a daily or weekly cycle's counters go when it closes, the once counters and
/// the open cycles' stay; a fact handled after its cycle closed is dropped (<c>late</c>) and counts and pays nothing, even one
/// received a second before the close; <c>Retention:ProcessedKeep</c> under 7 days refuses to start; a fact redelivered after its
/// processed row was purged is skipped by the watermark.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class ChallengeRetentionTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ChallengeEntry Slimes = new("slime_slayer", ChallengeTabs.Kills, ChallengeCycles.Once,
        new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime"]), [10, 50]);

    private static readonly ChallengeEntry WeeklySlimes = new("weekly_slimes", ChallengeTabs.Weekly, ChallengeCycles.Weekly,
        new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime"]), [5], Always: true);

    /// <summary>Sunday of 2026-W50, a second before the week closes.</summary>
    private static readonly DateTimeOffset LastSecond = new(2026, 12, 13, 23, 59, 59, TimeSpan.Zero);

    private async Task<ChallengesFactory> ReadyAsync(IReadOnlyDictionary<string, string?>? settings = null)
    {
        var factory = await ChallengesFactory.CreateAsync(stack, settings);
        await factory.ReadyAsync([Slimes, WeeklySlimes]);
        return factory;
    }

    /// <summary>DR7: at the close the week's and the past days' counters go; the once counter and the open week's stay.</summary>
    [Fact]
    public async Task ClosedCycles_ArePurgedAtTheClose_OnceAndOpenCyclesStay()
    {
        await using var factory = await ReadyAsync();
        var player = Guid.NewGuid();
        factory.Clock.Now = LastSecond;
        await factory.HandleAsync(Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 3)], LastSecond));
        await factory.ExecuteAsync(
            """
            INSERT INTO challenge_progress (player_id, challenge_id, cycle_key, value, updated_at) VALUES
              ($1, 'daily.keys', '2026-12-13', 2, now()), ($1, 'daily.keys', '2026-12-14', 1, now()), ($1, 'weekly_slimes', '2026-W51', 1, now())
            """, player);
        var retention = factory.Services.GetRequiredService<RetentionHost>();

        var before = await retention.RunPassAsync(Ct);   // still Sunday: nothing has closed
        factory.Clock.Now = LastSecond.AddSeconds(2);    // Monday of W51: W50 and the 13th are closed
        var after = await retention.RunPassAsync(Ct);

        Assert.Equal(0L, before.Count("closed_cycles", RetentionResults.Deleted));
        Assert.Equal(2L, after.Count("closed_cycles", RetentionResults.Deleted));   // 2026-W50 and 2026-12-13
        Assert.Equal(3, await factory.ProgressAsync(player, Slimes.Id));             // once: kept
        Assert.Equal(1, await factory.ProgressAsync(player, WeeklySlimes.Id, "2026-W51"));
        Assert.Equal(1L, await factory.CountAsync("SELECT count(*) FROM challenge_progress WHERE cycle_key = '2026-12-14'"));
        Assert.Equal(0L, await factory.CountAsync("SELECT count(*) FROM challenge_progress WHERE cycle_key IN ('2026-W50', '2026-12-13')"));
    }

    /// <summary>DR7, 6.3: received a second before the close, handled a second after it: late, no counter, no tier, nothing paid.</summary>
    [Fact]
    public async Task AFactHandledAfterItsCycleClosed_IsLate_AndCountsNothing()
    {
        await using var factory = await ReadyAsync();
        var player = Guid.NewGuid();
        factory.Clock.Now = LastSecond.AddSeconds(2);

        var results = await factory.HandleAsync(Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 7)], LastSecond));

        // The once counter is open for ever: it still counts; only the weekly increment is dropped. A fact whose every increment
        // is closed is late as a whole.
        Assert.Equal([ChallengeResults.Counted], results);
        Assert.Equal(7, await factory.ProgressAsync(player, Slimes.Id));
        Assert.Equal(0, await factory.ProgressAsync(player, WeeklySlimes.Id, "2026-W50"));
        Assert.DoesNotContain(await factory.OutboxAsync(), f => f.Payload.ChallengeId == WeeklySlimes.Id);

        await using var weeklyOnly = await ChallengesFactory.CreateAsync(stack);
        await weeklyOnly.ReadyAsync([WeeklySlimes]);
        weeklyOnly.Clock.Now = LastSecond.AddSeconds(2);
        Assert.Equal([ChallengeResults.Late], await weeklyOnly.HandleAsync(Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 7)], LastSecond)));
        Assert.Equal(0L, await weeklyOnly.CountAsync("SELECT count(*) FROM challenge_progress"));
        Assert.Empty(await weeklyOnly.OutboxAsync());
    }

    /// <summary>Spec 3.3: a closed cycle's counter must go no later than its facts' receipts, so ProcessedKeep under a week refuses to start.</summary>
    [Fact]
    public async Task ProcessedKeepUnderAWeek_RefusesToStart_AWeekStarts()
    {
        await using var shortKeep = await ChallengesFactory.CreateAsync(stack, new Dictionary<string, string?>
        {
            ["Retention:ProcessedKeep"] = "6.00:00:00",
        });
        var refused = Assert.ThrowsAny<Exception>(() => shortKeep.Services);
        Assert.Contains("ProcessedKeep", refused.ToString(), StringComparison.Ordinal);

        await using var week = await ChallengesFactory.CreateAsync(stack, new Dictionary<string, string?>
        {
            ["Retention:ProcessedKeep"] = "7.00:00:00",
        });
        Assert.NotNull(week.Services.GetRequiredService<RetentionHost>());
    }

    /// <summary>DR6, F5: redelivered after its processed row was purged, a fact is skipped by the watermark; progress is unchanged.</summary>
    [Fact]
    public async Task AFactRedeliveredAfterThePurge_IsSkippedByTheWatermark()
    {
        await using var factory = await ReadyAsync();
        var player = Guid.NewGuid();
        var watermark = factory.Services.GetRequiredService<FactWatermark<ChallengeFactsHandler>>();
        var fact = Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 4)]) with { Offset = 17, HighWatermark = 100, TopicId = "cnVuLXZlcmlmaWVkLTAwMg" };

        Assert.Equal([ChallengeResults.Counted], await factory.Handler.HandleBatchAsync([fact], watermark, Ct));
        await factory.ExecuteAsync("DELETE FROM challenge_processed_events");
        var again = await factory.Handler.HandleBatchAsync([fact], watermark, Ct);

        Assert.Equal([FactResults.Duplicate], again);
        Assert.Equal(4, await factory.ProgressAsync(player, Slimes.Id));
        Assert.Equal(fact.TopicId, await factory.ScalarAsync<string>(   // spec topic-ids 6.3
            "SELECT topic_id FROM challenge_consumer_offsets WHERE topic = $1 AND partition = $2", fact.Topic, fact.Partition));
    }
}
