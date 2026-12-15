using Npgsql;
using Rpg.Challenges.Tests.Infrastructure;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Challenges;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Verification;
using static Rpg.Challenges.Tests.Infrastructure.RunFacts;

namespace Rpg.Challenges.Tests;

/// <summary>
/// Spec challenges 2.2, 4 (slice 4j): the handler of rpg-challenges against a real Postgres, driven batch by batch as the consumer
/// would: duplicates (F1), crossing races (F5), any order (F6), tier jumps (F7), the cutover (F13), the week boundary (F14), versions in
/// force (F15), a retired rule (F16), the week's party (F17), a rejected run's verified prefix (F27), and one transaction for all.
/// </summary>
[Collection(StackCollection.Name)]
public class ChallengeFactTests(StackFixture stack)
{
    private static readonly ChallengeEntry Slimes = new("slime_slayer", ChallengeTabs.Kills, ChallengeCycles.Once,
        new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime"]), [10, 50, 200]);

    private static readonly ChallengeEntry Deep = new("deep", ChallengeTabs.Completions, ChallengeCycles.Once,
        new ChallengeCriterion(CriterionTypes.FloorReached), [3, 6, 9]);

    private static readonly ChallengeEntry Clears = new("clears", ChallengeTabs.Completions, ChallengeCycles.Once,
        new ChallengeCriterion(CriterionTypes.Clears), [1, 5]);

    private static readonly ChallengeEntry WeekParty = new("week_party", ChallengeTabs.Weekly, ChallengeCycles.Weekly,
        new ChallengeCriterion(CriterionTypes.RunWon, WeeklyParty: true), [1], Always: true);

    private static readonly ChallengeEntry[] Entries = [Slimes, Deep, Clears, WeekParty];

    private async Task<ChallengesFactory> ReadyAsync(IReadOnlyList<ChallengeEntry>? entries = null, IReadOnlyDictionary<string, int>? rules = null)
    {
        var factory = await ChallengesFactory.CreateAsync(stack);
        await factory.ReadyAsync(entries ?? Entries, rules: rules);
        return factory;
    }

    /// <summary>F1 (acceptance 1): the same ActionVerified twice (in one batch and in the next) counts once.</summary>
    [Fact]
    public async Task DuplicateFact_CountsOnce()
    {
        await using var factory = await ReadyAsync();
        var (player, run) = (Guid.NewGuid(), Guid.NewGuid());
        var fact = Kills(player, run, 4, [("enemy.slime", 12)]);

        Assert.Equal([ChallengeResults.Counted, ChallengeResults.Duplicate], await factory.HandleAsync(fact, fact));
        Assert.Equal([ChallengeResults.Duplicate], await factory.HandleAsync(fact));
        Assert.Equal(12, await factory.ProgressAsync(player, Slimes.Id));
        Assert.Equal(1, await factory.CountAsync("SELECT count(*) FROM challenge_completions"));
        Assert.Single(await factory.OutboxAsync());
    }

    /// <summary>F7: one fact past several tiers completes each, lowest first, each with its own fact and amount.</summary>
    [Fact]
    public async Task JumpOverTiers_CompletesEachTier()
    {
        await using var factory = await ReadyAsync();
        var (player, run) = (Guid.NewGuid(), Guid.NewGuid());

        await factory.HandleAsync(Kills(player, run, 4, [("enemy.slime", 60)]));

        var facts = await factory.OutboxAsync();
        Assert.Equal([1, 2], facts.Select(f => f.Payload.Tier));
        Assert.All(facts, f => Assert.Equal((Slimes.Id, 3, "once", "gems", 100, "standard", 1, player, run),
            (f.Payload.ChallengeId, f.Payload.TierCount, f.Payload.CycleKey, f.Payload.Currency, f.Payload.Amount, f.Payload.RewardRule,
             f.Payload.RuleVersion, f.PlayerId, f.RunId)));
        Assert.Equal(facts.Select(f => f.EventId), facts.Select(f => ChallengeFactsHandler.CompletionId(player, Slimes.Id, f.Payload.Tier, "once")));
    }

    /// <summary>
    /// Review: a catalog version that lowers a threshold under the counter completes that tier on the next increment (the read
    /// already shows it done); a tier completed before is never completed or paid again.
    /// </summary>
    [Fact]
    public async Task ALoweredThreshold_CompletesOnTheNextIncrement_OnlyOnce()
    {
        await using var factory = await ReadyAsync();
        var (player, run) = (Guid.NewGuid(), Guid.NewGuid());
        await factory.HandleAsync(Kills(player, run, 1, [("enemy.slime", 15)]));
        Assert.Equal([1], (await factory.OutboxAsync()).Select(f => f.Payload.Tier));

        var now = DateTimeOffset.UtcNow;
        await factory.AddCatalogAsync([Slimes with { Tiers = [5, 12, 200] }], now);
        await factory.HandleAsync(Kills(player, run, 2, [("enemy.slime", 1)], now.AddMinutes(1)));

        Assert.Equal([1, 2], (await factory.OutboxAsync()).Select(f => f.Payload.Tier));
        Assert.Equal(16, await factory.ProgressAsync(player, Slimes.Id));
    }

    /// <summary>F6: the facts of runs in any order give the same counters and the same completions (adds and maxes commute).</summary>
    [Fact]
    public async Task AnyOrder_SameProgress()
    {
        var player = Guid.NewGuid();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        FactMessage[] facts =
        [
            Kills(player, a, 3, [("enemy.slime", 7)]),
            Kills(player, a, 9, [("enemy.slime", 5)]),
            Run(player, a, RunStatus.Won, ["warrior"], floor: 7),
            Kills(player, b, 2, [("enemy.slime", 40)]),
            Run(player, b, RunStatus.Lost, ["warrior"], floor: 4),
        ];
        var orders = new[] { new[] { 0, 1, 2, 3, 4 }, [4, 3, 2, 1, 0], [2, 0, 4, 1, 3], [3, 4, 1, 2, 0] };
        var seen = new List<string>();
        foreach (var order in orders)
        {
            await using var factory = await ReadyAsync();
            foreach (var chunk in order.Chunk(2))   // in batches, as the consumer would
            {
                await factory.HandleAsync([.. chunk.Select(i => facts[i])]);
            }

            seen.Add(string.Join(",", await factory.ProgressAsync(player, Slimes.Id), await factory.ProgressAsync(player, Deep.Id),
                await factory.ProgressAsync(player, Clears.Id), await factory.CountAsync("SELECT count(*) FROM challenge_completions"),
                await factory.CountAsync("SELECT count(*) FROM challenge_outbox")));
        }

        Assert.Equal("52,8,1,5,5", seen[0]);   // slimes 10 and 50; deep (floor 8: 7 stairs) 3 and 6; clears 1
        Assert.All(seen, s => Assert.Equal(seen[0], s));
    }

    /// <summary>
    /// F5: two replicas (two transactions) cross the same tier at once, during a rebalance: the counter row lock orders them, and
    /// the completion's unique key keeps one row and one fact.
    /// </summary>
    [Fact]
    public async Task ConcurrentCrossing_CompletesOnce()
    {
        await using var factory = await ReadyAsync();
        var (player, run) = (Guid.NewGuid(), Guid.NewGuid());
        await factory.HandleAsync(Kills(player, run, 1, [("enemy.slime", 9)]));
        var handler = factory.Handler;

        // Different events that each cross tier 1 from 9 (the counter is at 9): whichever commits second sees 10 or more already.
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            Task.Run(() => handler.HandleBatchAsync([Kills(player, run, 10 + i, [("enemy.slime", 1)])], TestContext.Current.CancellationToken))));

        Assert.All(results, r => Assert.Equal([ChallengeResults.Counted], r));
        Assert.Equal(15, await factory.ProgressAsync(player, Slimes.Id));
        Assert.Equal(1, await factory.CountAsync("SELECT count(*) FROM challenge_completions WHERE tier = 1"));
        Assert.Single(await factory.OutboxAsync());

        // The same completion written again (a replica that read before the other committed) is kept once by the unique key.
        await factory.ExecuteAsync("UPDATE challenge_progress SET value = 0");
        Assert.Equal([ChallengeResults.Counted], await factory.HandleAsync(Kills(player, run, 30, [("enemy.slime", 10)])));
        Assert.Equal(1, await factory.CountAsync("SELECT count(*) FROM challenge_completions WHERE tier = 1"));
        Assert.Single(await factory.OutboxAsync());
    }

    /// <summary>
    /// F13: a fact of a run that started before the cutover counts nothing and leaves no row. One without a start (a Runs build
    /// before 4j) is judged by its own time: history before the cutover; after it, a wrong-order deploy (user 2026-12-09: Runs
    /// deploys first), so it is parked, never half-counted. A RunVerified without the 4j fields too.
    /// </summary>
    [Fact]
    public async Task BeforeCutover_IsNotCounted()
    {
        await using var factory = await ReadyAsync();
        await factory.ExecuteAsync("UPDATE challenge_cutover SET enabled_at = now() WHERE id = 1");
        var (player, run) = (Guid.NewGuid(), Guid.NewGuid());
        var now = DateTimeOffset.UtcNow;
        var old = Kills(player, run, 1, [("enemy.slime", 20)], now, runStartedAt: now.AddHours(-1));
        var oldRun = Run(player, run, RunStatus.Won, ["warrior"], 8, startedAt: now.AddHours(-1));
        var noStart = Message(FactTypes.ActionVerified, player, run,
            new ActionVerified(0, 2, 1, new RunAction("buy", 1), now, now, now), FactIds.Verified(run, 2), occurredAt: now.AddHours(-1));
        var fresh = Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 3)], now.AddMinutes(1), runStartedAt: now.AddMinutes(1));
        var freshRun = Guid.NewGuid();
        var freshAt = now.AddMinutes(2);
        var freshNoStart = Message(FactTypes.ActionVerified, player, freshRun,
            new ActionVerified(0, 1, 1, new RunAction(RunActionTypes.Battle, 1), freshAt, freshAt, freshAt,
                new BattleFacts("encounter.test", [], ["warrior"], null, [new KillCount("enemy.slime", 1)]), BattleOutcome.Victory),
            FactIds.Verified(freshRun, 1), occurredAt: freshAt);

        Assert.Equal([ChallengeResults.BeforeCutover, ChallengeResults.BeforeCutover, ChallengeResults.BeforeCutover, ChallengeResults.Counted],
            await factory.HandleAsync(old, oldRun, noStart, fresh));
        Assert.Equal(3, await factory.ProgressAsync(player, Slimes.Id));
        Assert.Equal(1, await factory.CountAsync("SELECT count(*) FROM challenge_processed_events"));

        var oldFormatRun = Message(FactTypes.RunVerified, player, freshRun,
            new RunVerified(RunStatus.Won, "ruleset", ["warrior"], 100, 8, 50, freshAt, freshAt), FactIds.RunVerified(freshRun),
            occurredAt: freshAt);
        foreach (var wrongOrder in new[] { freshNoStart, oldFormatRun })
        {
            var failure = await Assert.ThrowsAsync<PoisonFactException>(() => factory.HandleAsync(wrongOrder));
            Assert.Contains("Runs was deployed after Challenges", failure.Message);
        }

        Assert.Equal(3, await factory.ProgressAsync(player, Slimes.Id));
        Assert.Equal(1, await factory.CountAsync("SELECT count(*) FROM challenge_processed_events"));
    }

    /// <summary>F14, J7: a weekly win received Sunday 23:59:59 UTC counts for that week, whenever it is verified.</summary>
    [Fact]
    public async Task WeekBoundary_UsesReceiptTime()
    {
        var weeklySlimes = new ChallengeEntry("weekly_slimes", ChallengeTabs.Weekly, ChallengeCycles.Weekly,
            new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime"]), [5], Always: true);
        await using var factory = await ReadyAsync([weeklySlimes]);
        var (player, run) = (Guid.NewGuid(), Guid.NewGuid());
        var sunday = new DateTimeOffset(2026, 12, 13, 23, 59, 59, TimeSpan.Zero);
        var fact = Kills(player, run, 1, [("enemy.slime", 5)], sunday);   // verified later: occurred-at is now

        factory.Clock.Now = sunday;   // DR7: handled before the week closes (a moment later it would be late)
        await factory.HandleAsync(fact);
        factory.Clock.Now = sunday.AddSeconds(2);
        await factory.HandleAsync(Kills(player, run, 2, [("enemy.slime", 2)], sunday.AddSeconds(1)));

        Assert.Equal(5, await factory.ProgressAsync(player, weeklySlimes.Id, "2026-W50"));
        Assert.Equal(2, await factory.ProgressAsync(player, weeklySlimes.Id, "2026-W51"));
        var completed = Assert.Single(await factory.OutboxAsync());
        Assert.Equal(("2026-W50", sunday), (completed.Payload.CycleKey, completed.Payload.CompletedAt));
    }

    /// <summary>F15: a fact matches the catalog in force at its time; a removed entry stops counting; completions stay.</summary>
    [Fact]
    public async Task CatalogVersion_AtTheFactsTime()
    {
        await using var factory = await ReadyAsync();
        var bats = new ChallengeEntry("bats", ChallengeTabs.Kills, ChallengeCycles.Once,
            new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.bat"]), [1]);
        var change = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await factory.AddCatalogAsync([bats], change);   // version 2: slimes gone, bats added
        var player = Guid.NewGuid();

        await factory.HandleAsync(
            Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 10), ("enemy.bat", 1)], change.AddDays(-1)),   // version 1
            Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 10), ("enemy.bat", 1)], change.AddDays(1)));   // version 2

        Assert.Equal(10, await factory.ProgressAsync(player, Slimes.Id));
        Assert.Equal(1, await factory.ProgressAsync(player, bats.Id));
        Assert.Equal(["bats", "slime_slayer"],
            (await factory.OutboxAsync()).Select(f => f.Payload.ChallengeId).Order(StringComparer.Ordinal));
    }

    /// <summary>F15: what a tier pays is the reward rule's version in force at the fact's time.</summary>
    [Fact]
    public async Task RewardRule_AtTheFactsTime()
    {
        await using var factory = await ReadyAsync();
        var change = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await factory.AddRuleAsync("standard", 250, change);
        var (early, late) = (Guid.NewGuid(), Guid.NewGuid());

        await factory.HandleAsync(Kills(early, Guid.NewGuid(), 1, [("enemy.slime", 10)], change.AddSeconds(-1)),
            Kills(late, Guid.NewGuid(), 1, [("enemy.slime", 10)], change));

        var facts = await factory.OutboxAsync();
        Assert.Equal((100, 1), facts.Where(f => f.PlayerId == early).Select(f => (f.Payload.Amount, f.Payload.RuleVersion)).Single());
        Assert.Equal((250, 2), facts.Where(f => f.PlayerId == late).Select(f => (f.Payload.Amount, f.Payload.RuleVersion)).Single());
    }

    /// <summary>F16: a retired rule (amount 0) completes the tier with no gems and publishes nothing (so no grant, no prompt).</summary>
    [Fact]
    public async Task RetiredRule_CompletesWithoutPaying()
    {
        await using var factory = await ReadyAsync(rules: new Dictionary<string, int> { ["standard"] = 0 });
        var player = Guid.NewGuid();

        Assert.Equal([ChallengeResults.Counted], await factory.HandleAsync(Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 10)])));

        Assert.Equal(0, await factory.ScalarAsync<int>("SELECT amount FROM challenge_completions WHERE player_id = $1", player));
        Assert.Empty(await factory.OutboxAsync());
    }

    /// <summary>
    /// F17, J9: only a verified win with exactly the week's drawn party completes The Week's Party. A tampered run never reaches
    /// run.verified as RunVerified (it is rejected 2002 by Runs): its RunRejected counts nothing.
    /// </summary>
    [Fact]
    public async Task WeeklyParty_OnlyAnExactVerifiedWinCounts()
    {
        await using var factory = await ReadyAsync();
        var at = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var party = ChallengeWeeks.DrawParty("2026-W50", ChallengesFactory.Classes, 4);
        var other = ChallengesFactory.Classes.Except(party).Take(1).Concat(party.Skip(1)).ToList();
        var (winner, cheat, near) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var cheatRun = Guid.NewGuid();
        factory.Clock.Now = at.AddMinutes(1);   // DR7: inside W50

        await factory.HandleAsync(
            Run(winner, Guid.NewGuid(), RunStatus.Won, [.. party.Reverse()], 9, endedAt: at),
            Run(near, Guid.NewGuid(), RunStatus.Won, other, 9, endedAt: at),
            Message(FactTypes.RunRejected, cheat, cheatRun, new RunRejected(RunRejectedReasons.Replay, 40, at, at), FactIds.RunRejected(cheatRun)));

        Assert.Equal(1, await factory.ProgressAsync(winner, WeekParty.Id, "2026-W50"));
        Assert.Equal(0, await factory.ProgressAsync(near, WeekParty.Id, "2026-W50"));
        Assert.Equal(0, await factory.CountAsync("SELECT count(*) FROM challenge_progress WHERE player_id = $1", cheat));
    }

    /// <summary>F27, J1: a run's verified battles count even when a later step rejects it; its RunRejected counts nothing.</summary>
    [Fact]
    public async Task RejectedRun_VerifiedPrefixCounts_RunRejectedDoesNot()
    {
        await using var factory = await ReadyAsync();
        var (player, run) = (Guid.NewGuid(), Guid.NewGuid());
        var now = DateTimeOffset.UtcNow;

        var results = await factory.HandleAsync(Kills(player, run, 3, [("enemy.slime", 4)]), Kills(player, run, 7, [("enemy.slime", 6)]),
            Message(FactTypes.RunRejected, player, run, new RunRejected(RunRejectedReasons.Replay, 9, now, now), FactIds.RunRejected(run)));

        Assert.Equal([ChallengeResults.Counted, ChallengeResults.Counted, ChallengeResults.NoMatch], results);
        Assert.Equal(10, await factory.ProgressAsync(player, Slimes.Id));
        Assert.Equal(0, await factory.ProgressAsync(player, Clears.Id));
    }

    /// <summary>2.2: progress, completion and outbox row are one transaction: a failure after any of them leaves nothing.</summary>
    [Theory]
    [InlineData("challenge_processed_events")]
    [InlineData("challenge_progress")]
    [InlineData("challenge_completions")]
    [InlineData("challenge_outbox")]
    public async Task AFailureAfterAnyInsert_RollsBackAll(string table)
    {
        await using var factory = await ReadyAsync();
        await factory.ExecuteAsync($"""
            CREATE FUNCTION test_fail() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected'; END $$;
            CREATE TRIGGER test_fail AFTER INSERT ON {table} FOR EACH ROW EXECUTE FUNCTION test_fail();
            """);
        var player = Guid.NewGuid();
        var good = Kills(Guid.NewGuid(), Guid.NewGuid(), 1, [("enemy.rat", 1)]);   // counts nothing, but its processed row is written

        await Assert.ThrowsAsync<PostgresException>(() => factory.HandleAsync(good, Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 10)])));

        foreach (var t in new[] { "challenge_processed_events", "challenge_progress", "challenge_completions", "challenge_outbox" })
        {
            Assert.Equal(0, await factory.CountAsync($"SELECT count(*) FROM {t}"));
        }
    }

    /// <summary>
    /// No catalog yet: the fact is not handled (a "down" failure, so the host pauses and retries, never parks) and nothing is
    /// remembered; once a catalog exists the same fact counts against it (review: the facts read before the first seed are not lost).
    /// </summary>
    [Fact]
    public async Task NoCatalog_WaitsAndCountsOnceOneExists()
    {
        await using var factory = await ChallengesFactory.CreateAsync(stack);
        await factory.MigrateAsync();
        await factory.ExecuteAsync("UPDATE challenge_cutover SET enabled_at = '2020-01-01T00:00:00Z'");
        var player = Guid.NewGuid();
        var fact = Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 10)]);

        var failure = await Assert.ThrowsAsync<CatalogMissingException>(() => factory.HandleAsync(fact));
        Assert.Equal(FailureClass.Down, FactFailure.Classify(failure, TestContext.Current.CancellationToken));
        Assert.Equal(0, await factory.CountAsync("SELECT count(*) FROM challenge_processed_events"));

        await factory.AddRuleAsync("standard", 100, ChallengesFactory.Epoch);
        await factory.AddCatalogAsync([Slimes], DateTimeOffset.UtcNow);   // after the fact's start: it counts against the first version
        Assert.Equal([ChallengeResults.Counted], await factory.HandleAsync(fact));
        Assert.Equal(10, await factory.ProgressAsync(player, Slimes.Id));
    }
}
