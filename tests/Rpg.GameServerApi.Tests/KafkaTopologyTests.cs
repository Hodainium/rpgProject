using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Battle;
using Rpg.GameServerApi.Outbox;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Verification;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec kafka-jobs 2 ("Startup"), F14, F15 and 5.1: the job topics are created at startup with the configured counts, a
/// second startup changes nothing, a topic's own partition count is the truth (never changed by a service), a topic deleted
/// by hand is a transient failure, and the monitor exports the lag, the DLQ size and the partition counts.
/// </summary>
[Collection(StackCollection.Name)]
public class KafkaTopologyTests(StackFixture stack)
{
    private static readonly Dictionary<string, string?> Paused = new()
    {
        ["Outbox:Enabled"] = "false",
        ["Monitors:Interval"] = "01:00:00",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MissingTopics_AreCreatedAtStartup_AndASecondStartupIsANoOp()
    {
        var prefix = $"t{Guid.NewGuid():N}.";
        var settings = new Dictionary<string, string?>(Paused) { ["Kafka:TopicPrefix"] = prefix };
        await using (var first = await ApiFactory.RunsAsync(stack, settings: settings))
        {
            await first.KafkaReadyAsync();
        }

        await using var second = await ApiFactory.RunsAsync(stack, settings: settings);
        await second.KafkaReadyAsync();
        using var probe = KafkaProbe.For(second);

        Assert.Equal(4, probe.Partitions(VerifyTopics.Steps));
        Assert.All(VerifyTopics.RetryTiers, t => Assert.Equal(2, probe.Partitions(t.Topic)));
        Assert.Equal(2, probe.Partitions(VerifyTopics.DeadLetter));
        Assert.Equal(2, probe.Partitions(VerifyTopics.Verdicts));             // spec economy-split E5
        Assert.Equal(1, probe.Partitions(VerifyTopics.VerdictsDeadLetter));
        var config = await probe.Admin.DescribeConfigsAsync([new Confluent.Kafka.Admin.ConfigResource
        {
            Type = Confluent.Kafka.Admin.ResourceType.Topic, Name = probe.Topic(VerifyTopics.Steps),
        }]);
        Assert.Equal(((long)TimeSpan.FromDays(7).TotalMilliseconds).ToString(), config[0].Entries["retention.ms"].Value);
    }

    [Fact]
    public async Task APartitionMismatch_WarnsAndKeepsTheTopic()
    {
        var prefix = $"t{Guid.NewGuid():N}.";
        using (var setup = new KafkaProbe(stack.KafkaBootstrap, prefix))
        {
            await setup.CreateTopicAsync(VerifyTopics.Steps, 2);   // made by hand, smaller than configured
        }

        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?>(Paused)
        {
            ["Kafka:TopicPrefix"] = prefix,
        });
        await factory.KafkaReadyAsync();
        using var probe = KafkaProbe.For(factory);
        await factory.Services.GetRequiredService<BattleVerifyMonitor>().CountOnceAsync(Ct);
        var metrics = await PollMetricsAsync(factory, text => text.Contains("rpg_kafka_partitions"));

        Assert.Equal(2, probe.Partitions(VerifyTopics.Steps));   // F14: no service changes a count
        Assert.Equal("2", Sample(metrics, "rpg_kafka_partitions", "topic=\"verify.steps\""));
        Assert.Equal("2", Sample(metrics, "rpg_kafka_partitions", "topic=\"verify.steps.dlq\""));
    }

    /// <summary>
    /// F15 (user, 2026-11-29: stick with the spec): a topic deleted by hand after startup is never recreated by the API. The
    /// produce fails and the relay retries it as transient (never a dead letter), the partition gauge reads 0 for the
    /// VerifyTopicMissing alert, readiness stays up (uploads still commit), and once an operator recreates the topic the
    /// waiting job goes out.
    /// </summary>
    [Fact]
    public async Task ATopicDeletedByHand_IsNotRecreated_TheJobWaits_AndGoesOutOnceAnOperatorRecreatesIt()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await factory.KafkaReadyAsync();
        using var probe = KafkaProbe.For(factory);
        await probe.DeleteTopicsAsync(VerifyTopics.Steps);
        var connection = factory.Services.GetRequiredService<Rpg.GameServerApi.Infrastructure.KafkaConnection>();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!connection.Missing.Contains(VerifyTopics.Steps))
        {
            Assert.True(DateTime.UtcNow < deadline, "the connection never saw the topic missing");
            await Task.Delay(200, Ct);
        }

        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(
            new RunStartRequest(ApiFactory.TestRuleset, "descent", ["warrior"], Session: null), Ct);
        var relay = factory.Services.GetRequiredService<OutboxRelay>();
        await relay.RunOnceAsync(Ct);   // the produce fails (unknown topic) within message.timeout.ms

        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Equal(0, probe.Partitions(VerifyTopics.Steps));   // not recreated
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM outbox WHERE dead_lettered_at IS NOT NULL"));
        Assert.Equal(1L, await ScalarAsync(factory, "SELECT count(*) FROM outbox WHERE published_at IS NULL"));
        Assert.True(connection.IsHealthy, "readiness stays up: uploads still commit");
        await factory.Services.GetRequiredService<BattleVerifyMonitor>().CountOnceAsync(Ct);
        var metrics = await PollMetricsAsync(factory, text => text.Contains("rpg_kafka_partitions"));
        Assert.Equal("0", Sample(metrics, "rpg_kafka_partitions", "topic=\"verify.steps\""));

        await probe.CreateTopicAsync(VerifyTopics.Steps, 4);   // the operator's fix
        deadline = DateTime.UtcNow.AddSeconds(60);
        while (await ScalarAsync(factory, "SELECT count(*) FROM outbox WHERE published_at IS NULL") > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the job never went out after the topic was recreated");
            await ExecuteAsync(factory, "UPDATE outbox SET leased_until = NULL WHERE published_at IS NULL");   // skip the backoff
            await relay.RunOnceAsync(Ct);
            await Task.Delay(500, Ct);
        }

        Assert.Contains(probe.Read(), m => m.Job?.RunId.ToString("D") == run.RunId);
        deadline = DateTime.UtcNow.AddSeconds(30);
        while (connection.Missing.Count > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the connection never saw the topic back");
            await Task.Delay(200, Ct);
        }
    }

    /// <summary>
    /// Spec kafka-jobs 5.1 (K9): the lag comes from the admin client, no exporter. Since the economy-split review (user
    /// 2026-12-06) the dead-letter gauge counts Runs' open dead letters (Postgres), not the messages verify.steps.dlq keeps.
    /// </summary>
    [Fact]
    public async Task Monitor_ExportsTheConsumerLag_AndTheDeadLetters()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await factory.KafkaReadyAsync();
        using var probe = KafkaProbe.For(factory);
        var job = VerifyKafka.Body(new VerifyStepJob(Guid.NewGuid(), 0, 1, ApiFactory.TestRuleset, DateTimeOffset.UtcNow));
        // The verifier group has finished one job (committed past it); three more wait after it.
        var done = await probe.ProduceAsync(VerifyTopics.Steps, "k9", job);
        using (var consumer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
               {
                   BootstrapServers = stack.KafkaBootstrap, GroupId = factory.TopicPrefix + VerifyTopics.VerifierGroup,
                   EnableAutoCommit = false,
               }).Build())
        {
            consumer.Commit([new TopicPartitionOffset(done.TopicPartition, done.Offset + 1)]);
        }

        for (var i = 0; i < 3; i++)
        {
            await probe.ProduceAsync(VerifyTopics.Steps, $"k{i}", job);
        }

        await probe.ProduceAsync(VerifyTopics.RetryTiers[1].Topic, "k0", job);
        await probe.ProduceAsync(VerifyTopics.DeadLetter, "k0", job);   // kept for inspection: not counted
        await probe.ProduceAsync(VerifyTopics.DeadLetter, "k1", job);
        var alice = await (await ClientAsync(factory, "alice")).StartFencedRunAsync(
            new RunStartRequest(ApiFactory.TestRuleset, "descent", ["warrior"], Session: null), Ct);
        var bob = await (await ClientAsync(factory, "bob")).StartFencedRunAsync(new RunStartRequest(ApiFactory.TestRuleset, "descent", ["warrior"], Session: null), Ct);
        await using (var dead = factory.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().CreateCommand(
                         $"""
                          UPDATE run_steps SET dead_lettered_at = now(), dead_letter_reason = 'attempts';
                          UPDATE runs SET status = 'Abandoned' WHERE run_id = '{bob.RunId}';
                          """))
        {
            await dead.ExecuteNonQueryAsync(Ct);   // bob's run ended: no redrive can clear its dead letter, so it is not counted
        }

        await factory.Services.GetRequiredService<BattleVerifyMonitor>().CountOnceAsync(Ct);
        var metrics = await PollMetricsAsync(factory, text => text.Contains("rpg_verify_consumer_lag"));

        Assert.Equal("3", Sample(metrics, "rpg_verify_consumer_lag", "topic=\"steps\""));
        Assert.Equal("1", Sample(metrics, "rpg_verify_consumer_lag", "topic=\"retry\""));
        Assert.Equal("1", Unlabelled(metrics, "rpg_verify_dlq_messages"));   // alice's genesis step, not the two DLQ messages
        Assert.DoesNotContain("rpg_verify_queue_depth", metrics);   // spec kafka-jobs 5.1: removed
    }

    /// <summary>
    /// Review (economy-split PR 3): the parked gauges are counted from the tables on every pass, not only on a redrive, so
    /// VerdictsParked and EconomyPayoutsParked fire when a consumer parks.
    /// </summary>
    [Fact]
    public async Task Monitor_CountsTheParkedResultsAndFacts()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await using (var park = factory.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().CreateCommand(
                         """
                         INSERT INTO parked_verdicts (event_id, topic, partition, "offset", value, headers, reason, attempts)
                         VALUES (gen_random_uuid(), 't', 0, 1, decode('00', 'hex'), '[]', 'poison', 1);
                         INSERT INTO economy_parked_events (event_id, topic, partition, "offset", value, headers, reason, attempts)
                         VALUES (gen_random_uuid(), 't', 0, 1, decode('00', 'hex'), '[]', 'poison', 1), (gen_random_uuid(), 't', 0, 2, decode('00', 'hex'), '[]', 'poison', 1);
                         """))
        {
            await factory.Services.GetRequiredService<Rpg.GameServerApi.Migrations.MigrationRunner>().EnsureMigratedAsync(Ct);
            await park.ExecuteNonQueryAsync(Ct);
        }

        await factory.Services.GetRequiredService<BattleVerifyMonitor>().CountOnceAsync(Ct);
        var metrics = await PollMetricsAsync(factory, text => text.Contains("rpg_economy_runs_parked"));

        Assert.Equal("1", Unlabelled(metrics, "rpg_verdicts_parked"));
        Assert.Equal("2", Unlabelled(metrics, "rpg_economy_runs_parked"));
    }

    /// <summary>
    /// Review (user 2026-12-06): a retry tier the relay has emptied ends in a commit marker its group's offset never passes
    /// (lag 1 by the offsets alone); the read_committed peek finds nothing left and the gauge reads 0. A real job waiting
    /// after it is still counted.
    /// </summary>
    [Fact]
    public async Task Monitor_ACommitMarkerIsNoLag()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await factory.KafkaReadyAsync();
        using var probe = KafkaProbe.For(factory);
        var job = VerifyKafka.Body(new VerifyStepJob(Guid.NewGuid(), 0, 1, ApiFactory.TestRuleset, DateTimeOffset.UtcNow));
        using var producer = new ProducerBuilder<string, byte[]>(
            Rpg.Hosting.Kafka.KafkaClients.TransactionalProducer(probe.Options(), "monitor-test", "monitor-test")).Build();
        producer.InitTransactions(TimeSpan.FromSeconds(15));
        producer.BeginTransaction();
        var moved = await producer.ProduceAsync(probe.Topic(VerifyTopics.RetryTiers[0].Topic), new Message<string, byte[]> { Key = "k0", Value = job }, Ct);
        producer.CommitTransaction(TimeSpan.FromSeconds(15));
        using (var consumer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
               {
                   BootstrapServers = stack.KafkaBootstrap, GroupId = factory.TopicPrefix + VerifyTopics.RetryGroup, EnableAutoCommit = false,
               }).Build())
        {
            consumer.Commit([new TopicPartitionOffset(moved.TopicPartition, moved.Offset + 1)]);   // up to the marker
        }

        var monitor = factory.Services.GetRequiredService<BattleVerifyMonitor>();
        await monitor.CountOnceAsync(Ct);
        Assert.Equal("0", Sample(await PollMetricsAsync(factory, text => text.Contains("rpg_verify_consumer_lag")), "rpg_verify_consumer_lag", "topic=\"retry\""));

        await probe.ProduceAsync(VerifyTopics.RetryTiers[0].Topic, "k0", job);   // a job really waiting, behind the marker
        await monitor.CountOnceAsync(Ct);
        Assert.Equal("2", Sample(await PollMetricsAsync(factory,   // the scrape may answer from its cache for a moment
            text => Sample(text, "rpg_verify_consumer_lag", "topic=\"retry\"") == "2"), "rpg_verify_consumer_lag", "topic=\"retry\""));
    }

    /// <summary>The value of a gauge with no labels of its own (the exporter may still add its scope labels).</summary>
    private static string? Unlabelled(string metrics, string name) =>
        metrics.Split('\n').Where(line => line.StartsWith(name + " ", StringComparison.Ordinal) || line.StartsWith(name + "{", StringComparison.Ordinal))
            .Select(line => line[(line.LastIndexOf('}') + 1 is var i && i > 0 ? i : name.Length)..].Trim().Split(' ')[0])
            .FirstOrDefault();
}
