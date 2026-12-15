using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Verification;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec kafka-jobs 4.1 (F20): the stale-step sweeper writes a step's job again only when it is provably gone from Kafka:
/// Pending in the current epoch of a live run, old enough, no unpublished outbox row, every partition that could hold a
/// copy quiet on two sweeps in a row, and past its backoff. A job waiting in a backlog, running (uncommitted) or held in a
/// retry tier always leaves its partition non-quiet, however old the step is. The tests drive the sweeper by hand.
/// </summary>
[Collection(StackCollection.Name)]
public class StaleStepTests(StackFixture stack)
{
    private static readonly Dictionary<string, string?> Paused = new()
    {
        ["Outbox:Enabled"] = "false",
        ["Monitors:Interval"] = "01:00:00",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A started run whose genesis step is an hour old and whose job was published, then lost (the topic is empty).</summary>
    private static async Task<(ApiFactory Factory, Guid RunId, StaleStepSweeper Sweeper)> LostJobAsync(StackFixture stack)
    {
        var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await factory.KafkaReadyAsync();
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(
            new RunStartRequest(ApiFactory.TestRuleset, "descent", ["warrior"], Session: null), Ct);
        await ExecuteAsync(factory, "UPDATE run_steps SET created_at = now() - interval '1 hour'");
        await ExecuteAsync(factory, "DELETE FROM outbox");   // reached Kafka once (deleted on confirm), gone since
        return (factory, Guid.Parse(run.RunId), factory.Services.GetRequiredService<StaleStepSweeper>());
    }

    private static Task<long> UnpublishedAsync(ApiFactory factory) =>
        ScalarAsync(factory, "SELECT count(*) FROM outbox WHERE published_at IS NULL");

    [Fact]
    public async Task AStepWhoseJobIsGone_IsWrittenAgain_OnlyOnTheSecondQuietSweep()
    {
        var (factory, runId, sweeper) = await LostJobAsync(stack);
        await using var _ = factory;

        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));   // quiet once is not enough
        Assert.Equal(1, await sweeper.SweepOnceAsync(Ct));

        Assert.Equal(1L, await UnpublishedAsync(factory));
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM outbox WHERE key = '{runId}/0/0' AND published_at IS NULL AND destination = 'kafka' AND topic = 'verify.steps'"));
        Assert.Equal(1L, await ScalarAsync(factory, "SELECT requeues::bigint FROM run_steps"));
        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));   // the fresh job is in the outbox: left alone
        await factory.Services.GetRequiredService<Rpg.Hosting.Outbox.OutboxRelay>().RunOnceAsync(Ct);
        using var probe = KafkaProbe.For(factory);
        Assert.Equal(runId, Assert.Single(probe.Read()).Job!.RunId);   // exactly one fresh job reached Kafka
    }

    [Fact]
    public async Task AJobWaitingInABacklog_IsLeftAlone_HoweverOldTheStep()
    {
        var (factory, runId, sweeper) = await LostJobAsync(stack);
        await using var _ = factory;
        using var probe = KafkaProbe.For(factory);
        await probe.ProduceAsync(VerifyTopics.Steps, VerifyTopics.Key(runId, 0), JobBody(runId));   // nobody has read it yet

        for (var sweep = 0; sweep < 3; sweep++)
        {
            Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));
        }

        Assert.Equal(0L, await UnpublishedAsync(factory));
    }

    [Fact]
    public async Task AJobRunningInASlot_IsLeftAlone()
    {
        var (factory, runId, sweeper) = await LostJobAsync(stack);
        await using var _ = factory;
        using var probe = KafkaProbe.For(factory);
        // Something before it on its partition was finished; the job itself is fetched but not committed (running).
        var key = VerifyTopics.Key(runId, 0);
        var before = await probe.ProduceAsync(VerifyTopics.Steps, key, JobBody(runId));
        await probe.ProduceAsync(VerifyTopics.Steps, key, JobBody(runId));
        Commit(factory, VerifyTopics.VerifierGroup, before);

        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));
        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));
        Assert.Equal(0L, await UnpublishedAsync(factory));
    }

    [Fact]
    public async Task AJobHeldInARetryTier_IsLeftAlone()
    {
        var (factory, runId, sweeper) = await LostJobAsync(stack);
        await using var _ = factory;
        using var probe = KafkaProbe.For(factory);
        await probe.ProduceAsync(VerifyTopics.RetryTiers[2].Topic, VerifyTopics.Key(runId, 0), JobBody(runId),
            VerifyKafka.Headers(null, 3, notBefore: DateTimeOffset.UtcNow.AddMinutes(2)));

        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));
        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));
        Assert.Equal(0L, await UnpublishedAsync(factory));
    }

    /// <summary>
    /// Spec economy-split E6: the workers write the job topics in transactions, and a commit marker takes the offset after the
    /// job, so the group's committed offset stays one behind the end. Nothing readable is left: the partition is quiet, and a
    /// step whose job is gone is still written again.
    /// </summary>
    [Fact]
    public async Task APartitionEndingInACommitMarker_IsQuiet()
    {
        var (factory, runId, sweeper) = await LostJobAsync(stack);
        await using var _ = factory;
        using var probe = KafkaProbe.For(factory);
        using var producer = new ProducerBuilder<string, byte[]>(
            Rpg.Hosting.Kafka.KafkaClients.TransactionalProducer(probe.Options(), "sweeper-test", "sweeper-test")).Build();
        producer.InitTransactions(TimeSpan.FromSeconds(15));
        producer.BeginTransaction();
        var finished = await producer.ProduceAsync(probe.Topic(VerifyTopics.RetryTiers[0].Topic),
            new Message<string, byte[]> { Key = VerifyTopics.Key(runId, 0), Value = JobBody(runId) }, Ct);
        producer.CommitTransaction(TimeSpan.FromSeconds(15));
        Commit(factory, VerifyTopics.RetryGroup, finished);   // the relay moved it: committed up to the marker

        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));
        Assert.Equal(1, await sweeper.SweepOnceAsync(Ct));
    }

    /// <summary>Spec economy-split E5: the step's result waits on verify.verdicts for Runs: its job is not lost.</summary>
    [Fact]
    public async Task AResultWaitingForRuns_IsLeftAlone()
    {
        var (factory, runId, sweeper) = await LostJobAsync(stack);
        await using var _ = factory;
        using var probe = KafkaProbe.For(factory);
        await probe.ProduceAsync(VerifyTopics.Verdicts, runId.ToString("D"), [1]);   // Runs' consumer has not read it

        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));
        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));
        Assert.Equal(0L, await UnpublishedAsync(factory));
    }

    [Theory]
    [InlineData("""
                INSERT INTO outbox (id, destination, topic, key, type, payload)
                SELECT gen_random_uuid(), 'kafka', 'verify.steps', run_id::text || '/0/0', 'VerifyStepJob', '{}' FROM runs
                """, "an unpublished outbox row")]
    [InlineData("UPDATE run_steps SET dead_lettered_at = now(), dead_letter_reason = 'attempts'", "a dead-lettered step")]
    [InlineData("UPDATE runs SET epoch = 1", "a step of a voided epoch")]
    [InlineData("UPDATE runs SET status = 'Abandoned'", "a step of an ended run")]
    [InlineData("UPDATE run_steps SET created_at = now()", "a young step")]
    [InlineData("""
                INSERT INTO parked_verdicts (event_id, topic, partition, "offset", type, key, value, headers, reason, attempts)
                SELECT gen_random_uuid(), 'verify.verdicts', 0, 0, 'Verdict', run_id::text, '\x00', '[]', 'test', 3 FROM runs
                """, "a run with a parked result")]
    public async Task IsLeftAlone(string change, string what)
    {
        var (factory, _, sweeper) = await LostJobAsync(stack);
        await using var __ = factory;
        await ExecuteAsync(factory, change);
        var before = await ScalarAsync(factory, "SELECT count(*) FROM outbox");

        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));
        Assert.True(await sweeper.SweepOnceAsync(Ct) == 0, what);
        Assert.Equal(before, await ScalarAsync(factory, "SELECT count(*) FROM outbox"));
    }

    [Fact]
    public async Task ASecondRewrite_WaitsForTheBackoff()
    {
        var (factory, _, sweeper) = await LostJobAsync(stack);
        await using var _ = factory;
        await sweeper.SweepOnceAsync(Ct);
        Assert.Equal(1, await sweeper.SweepOnceAsync(Ct));
        await ExecuteAsync(factory, "DELETE FROM outbox");   // published (deleted on confirm) and lost again

        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));
        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));   // quiet twice, but the 10 min backoff has not passed
        await ExecuteAsync(factory, "UPDATE run_steps SET requeued_at = now() - interval '11 minutes'");
        Assert.Equal(0, await sweeper.SweepOnceAsync(Ct));   // a candidate again: quiet once
        Assert.Equal(1, await sweeper.SweepOnceAsync(Ct));   // and twice: written again
        Assert.Equal(2L, await ScalarAsync(factory, "SELECT requeues::bigint FROM run_steps"));
    }

    private static byte[] JobBody(Guid runId) =>
        VerifyKafka.Body(new VerifyStepJob(runId, 0, 0, ApiFactory.TestRuleset, DateTimeOffset.UtcNow));

    private static void Commit(ApiFactory factory, string group, DeliveryResult<string, byte[]> upTo)
    {
        using var consumer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
        {
            BootstrapServers = factory.KafkaBootstrap, GroupId = factory.TopicPrefix + group, EnableAutoCommit = false,
        }).Build();
        consumer.Commit([new TopicPartitionOffset(upTo.TopicPartition, upTo.Offset + 1)]);
    }
}
