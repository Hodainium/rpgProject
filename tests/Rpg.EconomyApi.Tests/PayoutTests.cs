using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;
using Testcontainers.PostgreSql;
using static Rpg.EconomyApi.Tests.Infrastructure.EconomyFixtures;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec economy-split E3 in Economy (PR 4a): the payouts moved from the API's consumer, over Economy's own tables. F3, F4, F5,
/// F21 and the poison cases, with facts shaped as Runs publishes them.
/// </summary>
[Collection(StackCollection.Name)]
public class PayoutTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BattleFacts Lich => new("enc.boss", ["boss.lich"], ["warrior"]);

    private static Task<long> WalletAsync(EconomyFactory factory, Guid player) =>
        factory.ScalarAsync<long>("SELECT COALESCE((SELECT gems FROM wallets WHERE player_id = $1), 0)", player);

    private static async Task<EconomyFactory> RulesAsync(StackFixture stack, IReadOnlyDictionary<string, string?>? settings = null,
        string? database = null, bool topics = false)
    {
        var factory = await EconomyFactory.CreateAsync(stack, settings, database, topics: topics);
        await BossRulesAsync(factory);
        return factory;
    }

    /// <summary>A boss win pays its rule to a player Economy never saw (the account row is made), once.</summary>
    [Fact]
    public async Task Payout_PaysABossWin_ToANewAccount()
    {
        await using var factory = await RulesAsync(stack);
        var player = Guid.NewGuid();

        var results = await factory.Handler.HandleBatchAsync([KafkaFacts.Verified(player, Guid.NewGuid(), 2, Lich)], Ct);

        Assert.Equal([FactResults.Processed], results);
        Assert.Equal(10, await WalletAsync(factory, player));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM accounts WHERE player_id = $1", player));
    }

    /// <summary>
    /// Spec challenges 6: the payout reads a <c>BattleFacts</c> that carries <c>Kills</c> (additive, 4j) exactly as one without:
    /// the same boss win pays the same, and the kills are Challenges' to count, not Economy's.
    /// </summary>
    [Fact]
    public async Task Payout_FactsWithKills_PayAsBefore()
    {
        await using var factory = await RulesAsync(stack);
        var player = Guid.NewGuid();
        var withKills = Lich with { Kills = [new KillCount("boss.lich", 1), new KillCount("enemy.grunt", 3)] };

        var results = await factory.Handler.HandleBatchAsync([KafkaFacts.Verified(player, Guid.NewGuid(), 2, withKills)], Ct);

        Assert.Equal([FactResults.Processed], results);
        Assert.Equal(10, await WalletAsync(factory, player));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger"));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM completion_marks"));
    }

    /// <summary>
    /// Spec data-retention F5 (acceptance 1, 2): a fact redelivered after its processed row was purged (a group reset) is skipped by
    /// the group's watermark, which the batch transaction raised; nothing is paid twice.
    /// </summary>
    [Fact]
    public async Task Payout_RedeliveredAfterThePurge_IsSkippedByTheWatermark()
    {
        await using var factory = await RulesAsync(stack);
        var player = Guid.NewGuid();
        var watermark = factory.Services.GetRequiredService<FactWatermark<RunFactsHandler>>();
        var fact = KafkaFacts.Verified(player, Guid.NewGuid(), 2, Lich) with { Offset = 41, HighWatermark = 100, TopicId = "cnVuLXZlcmlmaWVkLTAwMQ" };

        Assert.Equal([FactResults.Processed], await factory.Handler.HandleBatchAsync([fact], watermark, Ct));
        await factory.ExecuteAsync("DELETE FROM economy_processed_events");
        var again = await factory.Handler.HandleBatchAsync([fact], watermark, Ct);

        Assert.Equal([FactResults.Duplicate], again);
        Assert.Equal(10, await WalletAsync(factory, player));
        Assert.Equal(41L, await factory.ScalarAsync<long>(
            "SELECT applied_offset FROM economy_consumer_offsets WHERE topic = $1 AND partition = 0", fact.Topic));
        Assert.Equal(fact.TopicId, await factory.ScalarAsync<string>(   // spec topic-ids 6.3
            "SELECT topic_id FROM economy_consumer_offsets WHERE topic = $1 AND partition = 0", fact.Topic));
    }

    /// <summary>F3 (acceptance scenario 1): a fact delivered twice is skipped by its id; without that guard the mark and key hold.</summary>
    [Fact]
    public async Task Payout_DuplicateFact_PaysOnce()
    {
        await using var factory = await RulesAsync(stack);
        var player = Guid.NewGuid();
        var fact = KafkaFacts.Verified(player, Guid.NewGuid(), 2, Lich);
        await factory.Handler.HandleBatchAsync([fact], Ct);

        Assert.Equal([FactResults.Duplicate], await factory.Handler.HandleBatchAsync([fact], Ct));
        await factory.ExecuteAsync("DELETE FROM economy_processed_events");
        await factory.Handler.HandleBatchAsync([fact], Ct);

        Assert.Equal(10, await WalletAsync(factory, player));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger"));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM completion_marks"));
    }

    /// <summary>F5: the group replays the history (processed events empty): paid battles hit their marks; a pre-4h fact pays nothing.</summary>
    [Fact]
    public async Task Payout_ReplayFromZero_NoDoublePay()
    {
        await using var factory = await RulesAsync(stack);
        var player = Guid.NewGuid();
        var run = RunIds.Next();
        var fact = KafkaFacts.Verified(player, run, 2, Lich);
        await factory.Handler.HandleBatchAsync([fact], Ct);
        await factory.ExecuteAsync("DELETE FROM economy_processed_events");
        var legacy = KafkaFacts.Verified(player, run, 2, facts: null);   // no Facts, no Outcome: written before 4h

        var results = await factory.Handler.HandleBatchAsync([legacy, fact], Ct);

        Assert.Equal([FactResults.Processed, FactResults.Processed], results);
        Assert.Equal(10, await WalletAsync(factory, player));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger"));
    }

    /// <summary>A defeat, or a win with nothing to pay, is recorded as handled and pays nothing.</summary>
    [Fact]
    public async Task Payout_ADefeat_PaysNothing()
    {
        await using var factory = await RulesAsync(stack);
        var player = Guid.NewGuid();

        await factory.Handler.HandleBatchAsync([KafkaFacts.Verified(player, Guid.NewGuid(), 2, Lich, BattleOutcome.Defeat)], Ct);

        Assert.Equal(0, await WalletAsync(factory, player));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM economy_processed_events"));
    }

    /// <summary>F20 in Economy: an unknown version, or a battle fact without its battle, is refused (parked), never paid or dropped.</summary>
    [Theory]
    [InlineData("version")]
    [InlineData("battle")]
    public async Task APoisonFact_IsRefused_NotPaid(string broken)
    {
        await using var factory = await RulesAsync(stack);
        var player = Guid.NewGuid();
        var fact = KafkaFacts.Verified(player, Guid.NewGuid(), 2, Lich);
        var json = JsonNode.Parse(fact.Value)!.AsObject();
        if (broken == "battle")
        {
            json["payload"]!["action"]!["battle"] = null;
        }
        else
        {
            json["schemaVersion"] = 2;
        }

        var message = fact with { Value = System.Text.Encoding.UTF8.GetBytes(json.ToJsonString()) };

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => factory.Handler.HandleBatchAsync([message], Ct));
        Assert.True(thrown is PoisonFactException or System.Text.Json.JsonException or NotSupportedException,
            $"{thrown.GetType().Name} is not parked by the host");
        Assert.Equal(0, await WalletAsync(factory, player));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM economy_processed_events"));
    }

    /// <summary>F4 (acceptance scenario 2): the consumer dies after its commit, before its offset commit: read again, skipped.</summary>
    [Fact]
    public async Task PayoutConsumer_KilledAfterCommit()
    {
        await using var factory = await RulesAsync(stack, new Dictionary<string, string?> { ["EconomyRuns:Enabled"] = "true" }, topics: true);
        var player = Guid.NewGuid();
        var kills = 0;
        factory.Handler.AfterCommitHook = () => Interlocked.Increment(ref kills) == 1
            ? throw new InvalidOperationException("killed after the commit")
            : Task.CompletedTask;

        await KafkaFacts.ProduceAsync(factory.KafkaBootstrap, factory.Prefix, [KafkaFacts.Verified(player, Guid.NewGuid(), 2, Lich)]);

        await Eventually.TrueAsync(async () => Volatile.Read(ref kills) >= 2 && await WalletAsync(factory, player) == 10,
            "the paid fact read again");
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger"));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM economy_parked_events"));
    }

    /// <summary>The consumer reads run.verified only (spec remove-run-lock RL6): the win pays, and the run's run.facts are not its own.</summary>
    [Fact]
    public async Task TheConsumer_ReadsRunVerifiedOnly()
    {
        await using var factory = await RulesAsync(stack,
            new Dictionary<string, string?> { ["EconomyRuns:Enabled"] = "true" }, topics: true);
        var player = Guid.NewGuid();
        var run = RunIds.Next();
        await factory.MigrateAsync();

        await KafkaFacts.ProduceAsync(factory.KafkaBootstrap, factory.Prefix,
            [KafkaFacts.Started(player, run), KafkaFacts.Verified(player, run, 2, Lich), KafkaFacts.Ended(player, run)]);

        await Eventually.TrueAsync(async () => await WalletAsync(factory, player) == 10, "the win paid");
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM economy_processed_events"));
        Assert.DoesNotContain(EconomyLagMonitor.Watched, w => w.Topic == FactTopics.RunFacts);
    }

    /// <summary>
    /// Spec economy-split 5 (user 2026-12-07): rpg_economy_consumer_lag per group. Payouts paused: the win waits on run.verified
    /// (rpg-economy-runs lags by it) while the grant group lags by nothing.
    /// </summary>
    [Fact]
    public async Task ConsumerLag_IsReadPerGroup()
    {
        await using var factory = await RulesAsync(stack,
            new Dictionary<string, string?>
            {
                ["EconomyRuns:Enabled"] = "true", ["Settlement:Enabled"] = "false",
                ["Monitors:Interval"] = "00:00:00.200",
            }, topics: true);
        var player = Guid.NewGuid();
        var run = RunIds.Next();
        await factory.MigrateAsync();
        var monitor = factory.Services.GetRequiredService<EconomyLagMonitor>();

        await KafkaFacts.ProduceAsync(factory.KafkaBootstrap, factory.Prefix,
            [KafkaFacts.Started(player, run), KafkaFacts.Verified(player, run, 2, Lich), KafkaFacts.Ended(player, run)]);

        await Eventually.TrueAsync(() => Task.FromResult(
                monitor.Lag.GetValueOrDefault(EconomyRunFacts.Group, -1) == 1
                && monitor.Lag.GetValueOrDefault(ChallengeConsumers.GrantsGroup, -1) == 0   // spec challenges 5: challenge.facts missing
                && monitor.Lag.Count == EconomyLagMonitor.Watched.Count),
            "the paused payout group lags by the win, the grant group by nothing");
    }

    /// <summary>While payouts are paused no parked fact is redriven (409), named or not: it would pay past the pause.</summary>
    [Fact]
    public async Task PayoutsPaused_ARedriveIsRefused()
    {
        await using var factory = await RulesAsync(stack, new Dictionary<string, string?> { ["Settlement:Enabled"] = "false" });
        var player = Guid.NewGuid();
        await factory.MigrateAsync();
        var kafka = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Rpg.Hosting.Kafka.KafkaOptions>>().Value;
        var parked = KafkaFacts.Verified(player, RunIds.Next(), 2, Lich);
        await factory.ExecuteAsync(
            """
            INSERT INTO economy_parked_events (event_id, topic, partition, "offset", type, key, value, headers, reason, attempts)
            VALUES ($1, $2, 0, 1, $3, $4, $5, $6::jsonb, 'test', 1)
            """, parked.MessageId!.Value, kafka.Topic(parked.Name), parked.Type!, player.ToString("D"), parked.Value, parked.HeadersJson());
        using var ops = factory.CreateClient();
        ops.DefaultRequestHeaders.Authorization = new("Bearer", Rpg.GameServerApi.Tests.Infrastructure.TestTokens.Issue(
            "ops-" + Guid.NewGuid().ToString("N"), [PlayerAuth.OpsAdminRole]).AccessToken);

        using var all = await ops.PostAsJsonAsync("/api/v1/admin/economy-runs/redrive", new EconomyRedriveRequest(), Ct);
        using var named = await ops.PostAsJsonAsync("/api/v1/admin/economy-runs/redrive", new EconomyRedriveRequest(parked.MessageId), Ct);

        Assert.Equal((System.Net.HttpStatusCode.Conflict, System.Net.HttpStatusCode.Conflict), (all.StatusCode, named.StatusCode));
        Assert.Equal(0, await WalletAsync(factory, player));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM economy_parked_events"));   // the payout waits
    }

    /// <summary>F21: Economy's database down: the consumer pauses (nothing parked), then pays once it is back.</summary>
    [Fact]
    public async Task PayoutConsumer_DbDown_Pauses()
    {
        await using var postgres = new PostgreSqlBuilder(StackFixture.PostgresImage).Build();
        await postgres.StartAsync(Ct);
        var connection = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString()) { Timeout = 3, CommandTimeout = 3 }.ConnectionString;
        await using var factory = await RulesAsync(stack, new Dictionary<string, string?> { ["EconomyRuns:Enabled"] = "true" }, connection,
            topics: true);
        var player = Guid.NewGuid();

        await postgres.PauseAsync(Ct);
        await KafkaFacts.ProduceAsync(factory.KafkaBootstrap, factory.Prefix, [KafkaFacts.Verified(player, Guid.NewGuid(), 2, Lich)]);
        await Eventually.TrueAsync(() => Task.FromResult(factory.Consumer.Paused), "the consumer pauses", TimeSpan.FromSeconds(60));
        await postgres.UnpauseAsync(Ct);

        await Eventually.TrueAsync(async () => await WalletAsync(factory, player) == 10, "the win paid", TimeSpan.FromSeconds(90));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM economy_parked_events"));
    }
}
