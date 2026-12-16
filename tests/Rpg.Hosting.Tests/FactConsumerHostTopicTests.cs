using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Rpg.Hosting.Tests.Infrastructure;

namespace Rpg.Hosting.Tests;

/// <summary>
/// Spec topic-ids 6.1 (TI2) and 6.2: the host stamps every message with its topic's id, so a consumer whose topic was deleted and
/// recreated (data-retention F12's known limit) consumes the new topic whole, whether it was down meanwhile (T1) or running (T2), and
/// a describe that fails holds the batch as a down database does (T5).
/// </summary>
[Collection(StackCollection.Name)]
public sealed class FactConsumerHostTopicTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewPrefix() => $"t{Guid.NewGuid():N}.";

    private IAdminClient Admin() => new AdminClientBuilder(new AdminClientConfig { BootstrapServers = stack.KafkaBootstrap }).Build();

    private async Task CreateTopicAsync(string topic, int partitions = 1)
    {
        using var admin = Admin();
        await Eventually.TrueAsync(async () =>
        {
            try
            {
                await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = partitions, ReplicationFactor = 1 }]);
                return true;
            }
            catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code == ErrorCode.TopicAlreadyExists))
            {
                return false;   // a deleted topic is still being removed
            }
        }, $"{topic} is created");
    }

    private async Task RecreateTopicAsync(string topic, int partitions = 1)
    {
        using (var admin = Admin())
        {
            await admin.DeleteTopicsAsync([topic]);
        }

        await CreateTopicAsync(topic, partitions);
    }

    private async Task<string> TopicIdAsync(string topic)
    {
        using var admin = Admin();
        var result = await admin.DescribeTopicsAsync(TopicCollection.OfTopicNames([topic]));
        return KafkaFactTopicIds.Format(result.TopicDescriptions.Single().TopicId);
    }

    private static List<Message<byte[], byte[]>> Facts(int count, string tag) =>
        Enumerable.Range(0, count).Select(i => LedgerService.Message(Guid.NewGuid(), "one", $"{tag}{i}")).ToList();

    private static async Task<(long Offset, string? TopicId)> RowAsync(LedgerService service)
    {
        await using var command = service.Data.CreateCommand(
            $"SELECT applied_offset, topic_id FROM ledger_consumer_offsets WHERE topic = '{service.Prefix}{LedgerService.Facts}'");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct), "no watermark row");
        return (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    /// <summary>TI2: Kafka's URL-safe form, fixed by a known id (the halves big-endian, <c>_</c> and <c>-</c>, no padding).</summary>
    [Fact]
    public void TheFormat_IsUrlSafeBase64OfTheBigEndianHalves() =>
        Assert.Equal("_-8AAAAAAAAAAAAAAAAAAQ", KafkaFactTopicIds.Format(new Uuid(unchecked((long)0xFFEF000000000000UL), 1)));

    /// <summary>
    /// TI2: the id the host stores is the one <c>kafka-topics.sh --describe</c> prints (an operator compares them by eye). Ids are
    /// random, so a single topic may contain neither <c>_</c> nor <c>-</c>: several are compared.
    /// </summary>
    [Fact]
    public async Task TheStoredForm_IsWhatKafkaTopicsDescribePrints()
    {
        for (var i = 0; i < 8; i++)
        {
            await CompareWithTheCliAsync();
        }
    }

    private async Task CompareWithTheCliAsync()
    {
        var topic = NewPrefix() + LedgerService.Facts;
        await CreateTopicAsync(topic);

        var cli = await stack.Kafka.ExecAsync(
            ["/opt/kafka/bin/kafka-topics.sh", "--bootstrap-server", "localhost:9093", "--describe", "--topic", topic], Ct);

        Assert.True(cli.ExitCode == 0, cli.Stderr);
        var printed = System.Text.RegularExpressions.Regex.Match(cli.Stdout, @"TopicId:\s*(\S+)");
        Assert.True(printed.Success, cli.Stdout);
        Assert.Equal(printed.Groups[1].Value, await TopicIdAsync(topic));
    }

    /// <summary>
    /// T1 (F12's limit): the consumer is down while its topic is deleted, recreated and refilled past the old offset, and its receipts
    /// are purged. Started again it consumes all 15 new facts, once: the stored id differs, so the old watermark is ignored.
    /// </summary>
    [Fact]
    public async Task ARecreatedTopic_WhileTheConsumerIsDown_IsConsumedWhole()
    {
        var prefix = NewPrefix();
        await CreateTopicAsync(prefix + LedgerService.Facts);
        var database = await stack.NewDatabaseAsync();
        var group = "ledger-" + Guid.NewGuid().ToString("N")[..8];
        string oldId;
        await using (var before = new LedgerService(stack, database, prefix, group, watermark: true, topics: [LedgerService.Facts]))
        {
            await before.MigrateAsync();
            await LedgerService.ProduceAsync(stack.KafkaBootstrap, prefix, LedgerService.Facts, Facts(10, "old"));
            await before.StartAsync();
            await Eventually.TrueAsync(async () => await before.CountAsync("SELECT count(*) FROM ledger") == 10, "the first 10 are applied");
            oldId = (await RowAsync(before)).TopicId!;
            Assert.Equal((9L, oldId), await RowAsync(before));
        }

        await RecreateTopicAsync(prefix + LedgerService.Facts);
        await LedgerService.ProduceAsync(stack.KafkaBootstrap, prefix, LedgerService.Facts, Facts(15, "new"));
        var newId = await TopicIdAsync(prefix + LedgerService.Facts);
        Assert.NotEqual(oldId, newId);

        await using var after = new LedgerService(stack, database, prefix, group, watermark: true, topics: [LedgerService.Facts]);
        await after.CountAsync("WITH gone AS (DELETE FROM ledger RETURNING 1) SELECT count(*) FROM gone");   // DR5: receipts purged
        await after.StartAsync();

        await Eventually.TrueAsync(async () => await after.CountAsync("SELECT count(*) FROM ledger") == 15, "all 15 new facts are applied");
        Assert.Equal(15, after.Metrics.Count(FactResults.Processed));
        Assert.Equal(0, after.Metrics.Count(FactResults.Duplicate));
        Assert.Equal(1, after.Metrics.Count(FactResults.TopicRecreated));
        Assert.Equal(0, after.Metrics.Count(FactResults.WatermarkGap));
        Assert.Equal((14L, newId), await RowAsync(after));
        Assert.Contains(after.Logs.Lines, line => line.Contains(oldId, StringComparison.Ordinal) && line.Contains(newId, StringComparison.Ordinal));
    }

    /// <summary>
    /// T2 (TI5): the same with the consumer running throughout, in the order a lost topic comes back: recreated empty, the consumer
    /// fetches from it (its old position is out of range: reset to the earliest, auto.offset.reset), then refilled. The first new
    /// message comes at offset 0 after 9: the offsets went backwards, the id is looked up again, the watermark resets; every new
    /// fact is applied once.
    /// </summary>
    [Fact]
    public async Task ARecreatedTopic_WhileTheConsumerRuns_IsConsumedWhole()
    {
        var prefix = NewPrefix();
        await CreateTopicAsync(prefix + LedgerService.Facts);
        await using var service = new LedgerService(stack, await stack.NewDatabaseAsync(), prefix, watermark: true,
            topics: [LedgerService.Facts]);
        await service.MigrateAsync();
        await LedgerService.ProduceAsync(stack.KafkaBootstrap, prefix, LedgerService.Facts, Facts(10, "old"));
        await service.StartAsync();
        await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger") == 10, "the first 10 are applied");
        var oldId = (await RowAsync(service)).TopicId;

        await RecreateTopicAsync(prefix + LedgerService.Facts);
        await Task.Delay(TimeSpan.FromSeconds(5), Ct);   // the running consumer fetches from the empty topic
        await LedgerService.ProduceAsync(stack.KafkaBootstrap, prefix, LedgerService.Facts, Facts(15, "new"));
        var newId = await TopicIdAsync(prefix + LedgerService.Facts);
        Assert.NotEqual(oldId, newId);

        await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger") == 25, "all 15 new facts are applied");
        Assert.Equal(25, service.Metrics.Count(FactResults.Processed));
        Assert.Equal(1, service.Metrics.Count(FactResults.TopicRecreated));
        Assert.Equal((14L, newId), await RowAsync(service));

        // The path is TI5's (measured on the pinned broker, 2026-12-16): no rebalance; the offsets went backwards (9 to 0), the id was
        // looked up again and found changed.
        Assert.Contains(service.Logs.Lines, line => line.Contains("went backwards (from 9 to 0)", StringComparison.Ordinal));
        Assert.Contains(service.Logs.Lines, line => line.Contains($"changed from {oldId} to {newId}", StringComparison.Ordinal));
    }

    /// <summary>
    /// TI5 (review): a partition idle since its assignment has no last offset to go backwards from. Its topic was looked up already
    /// (another partition is busy), then recreated: the idle partition's first message (out of range, reset to 0) triggers a new
    /// lookup, so it is a recreate (reset, new id), not a gap under the old id.
    /// </summary>
    [Fact]
    public async Task APartitionIdleSinceItsAssignment_SeesItsTopicRecreated()
    {
        var prefix = NewPrefix();
        var topic = prefix + LedgerService.Facts;
        await CreateTopicAsync(topic, partitions: 2);
        var database = await stack.NewDatabaseAsync();
        var group = "ledger-" + Guid.NewGuid().ToString("N")[..8];
        await ProduceToAsync(topic, 1, Facts(5, "p1-"));
        await using (var before = new LedgerService(stack, database, prefix, group, watermark: true, topics: [LedgerService.Facts]))
        {
            await before.MigrateAsync();
            await before.StartAsync();
            await Eventually.TrueAsync(async () => await before.CountAsync("SELECT count(*) FROM ledger") == 5, "partition 1's 5 are applied");
        }

        var oldId = await TopicIdAsync(topic);
        await using var service = new LedgerService(stack, database, prefix, group, watermark: true, topics: [LedgerService.Facts]);
        await service.StartAsync();
        await ProduceToAsync(topic, 0, Facts(3, "p0-"));   // partition 0 is busy: the topic is looked up; partition 1 stays idle
        await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger") == 8, "partition 0's 3 are applied");

        await RecreateTopicAsync(topic, partitions: 2);
        await Task.Delay(TimeSpan.FromSeconds(5), Ct);
        await ProduceToAsync(topic, 1, Facts(3, "new-"));
        var newId = await TopicIdAsync(topic);
        Assert.NotEqual(oldId, newId);

        await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger") == 11, "the 3 new facts are applied");
        Assert.Equal(1, service.Metrics.Count(FactResults.TopicRecreated));
        Assert.Equal(0, service.Metrics.Count(FactResults.WatermarkGap));
        Assert.Equal(1L, await service.CountAsync(
            $"SELECT count(*) FROM ledger_consumer_offsets WHERE partition = 1 AND applied_offset = 2 AND topic_id = '{newId}'"));
    }

    private async Task ProduceToAsync(string topic, int partition, IEnumerable<Message<byte[], byte[]>> facts)
    {
        using var producer = new ProducerBuilder<byte[], byte[]>(new ProducerConfig { BootstrapServers = stack.KafkaBootstrap }).Build();
        foreach (var fact in facts)
        {
            await producer.ProduceAsync(new TopicPartition(topic, new Partition(partition)), fact, Ct);
        }
    }

    /// <summary>
    /// L4, a known limit proven (spec topic-ids 4): a topic recreated and refilled past the old position before the running consumer
    /// fetches again is read from the old position. librdkafka keeps its position (valid on the new topic), so the offsets never go
    /// backwards and no lookup happens: new offsets 0-9 are never read, 10-14 are applied under the old id. Expected today; L1's rule
    /// (no refill into a live topic) prevents it. If this test fails, librdkafka's behaviour changed: revisit TI5 (and L4).
    /// </summary>
    [Fact]
    public async Task L4_ATopicRefilledPastTheOldPosition_BeforeTheConsumerFetches_IsReadFromTheOldPosition()
    {
        var prefix = NewPrefix();
        var topic = prefix + LedgerService.Facts;
        await CreateTopicAsync(topic);
        await using var service = new LedgerService(stack, await stack.NewDatabaseAsync(), prefix, watermark: true,
            topics: [LedgerService.Facts]);
        await service.MigrateAsync();
        await LedgerService.ProduceAsync(stack.KafkaBootstrap, prefix, LedgerService.Facts, Facts(10, "old"));
        await service.StartAsync();
        await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger") == 10, "the first 10 are applied");
        var oldId = (await RowAsync(service)).TopicId;

        // Delete, recreate and refill at once, faster than the consumer's next fetch.
        using (var producer = new ProducerBuilder<byte[], byte[]>(new ProducerConfig { BootstrapServers = stack.KafkaBootstrap }).Build())
        {
            await RecreateTopicAsync(topic);
            foreach (var fact in Facts(15, "new"))
            {
                await producer.ProduceAsync(topic, fact, Ct);
            }
        }

        await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger") == 15, "new 10-14 are applied");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);   // and nothing more comes
        Assert.Equal(15L, await service.CountAsync("SELECT count(*) FROM ledger"));
        Assert.Equal(15L, await service.CountAsync("SELECT count(*) FROM ledger WHERE value LIKE 'old%' OR value IN ('new10', 'new11', 'new12', 'new13', 'new14')"));
        Assert.Equal(0, service.Metrics.Count(FactResults.TopicRecreated));
        Assert.Equal((14L, oldId), await RowAsync(service));
    }

    /// <summary>
    /// TI5's precondition (spec topic-ids 4): every fact consumer resets an out-of-range position to the earliest offset. With latest,
    /// a recreated topic's facts written before the consumer's next fetch would be skipped, and the offsets would never go backwards.
    /// </summary>
    [Fact]
    public void FactConsumers_ResetToTheEarliestOffset() =>
        Assert.Equal(AutoOffsetReset.Earliest, KafkaClients.Consumer(new KafkaOptions(), "g", null, "c").AutoOffsetReset);

    /// <summary>
    /// T5 (TI7): the describe fails twice. The host holds (every partition paused; nothing handled, committed or written), counts
    /// <c>topic_id_unknown</c> per failed describe, retries with the down backoff; once it answers, every message is handled once with
    /// the id and the partitions resume.
    /// </summary>
    [Fact]
    public async Task ADescribeThatFails_HoldsTheBatch_UntilItAnswers()
    {
        var prefix = NewPrefix();
        await LedgerService.EnsureTopicsAsync(stack.KafkaBootstrap, prefix);
        await LedgerService.ProduceAsync(stack.KafkaBootstrap, prefix, LedgerService.Facts,
            Enumerable.Range(0, 20).Select(i => LedgerService.Message(Guid.NewGuid(), $"k{i % 5}", $"v{i}")));
        var fake = new FailingTopicIds(failures: 2);
        var group = "ledger-" + Guid.NewGuid().ToString("N")[..8];
        await using var service = new LedgerService(stack, await stack.NewDatabaseAsync(), prefix, group, watermark: true,
            topicIds: options => fake.Wrap(options));
        await service.MigrateAsync();
        await service.StartAsync();

        // The third describe waits for the test: the host is held after two failures.
        await Eventually.TrueAsync(() => Task.FromResult(fake.Calls >= 3 && service.Consumer.Paused), "two describes failed and the host holds");
        Assert.Equal(2, service.Metrics.Count(FactResults.TopicIdUnknown));
        Assert.Equal(0L, await service.CountAsync("SELECT count(*) FROM ledger"));
        Assert.Equal(0L, await service.CountAsync("SELECT count(*) FROM ledger_consumer_offsets"));
        Assert.Equal(0L, await service.CountAsync("SELECT count(*) FROM ledger_parked"));
        Assert.DoesNotContain(service.Metrics.Events, e => e.Result == FactResults.Processed);
        using (var admin = Admin())
        {
            var committed = await admin.ListConsumerGroupOffsetsAsync([new ConsumerGroupTopicPartitions(prefix + group, null)]);
            Assert.All(committed.SelectMany(g => g.Partitions), p => Assert.Equal(Offset.Unset, p.Offset));
        }

        fake.Answer();
        await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger") == 20, "all 20 are applied");
        await Eventually.TrueAsync(() => Task.FromResult(!service.Consumer.Paused), "the consumer resumes");
        Assert.Equal(20, service.Metrics.Count(FactResults.Processed));
        Assert.Equal(2, service.Metrics.Count(FactResults.TopicIdUnknown));
        var id = await TopicIdAsync(prefix + LedgerService.Facts);
        Assert.Equal(0L, await service.CountAsync(
            $"SELECT count(*) FROM ledger_consumer_offsets WHERE topic = '{prefix}{LedgerService.Facts}' AND topic_id IS DISTINCT FROM '{id}'"));
    }

    /// <summary>Kafka's admin API behind a gate: the first <c>failures</c> describes throw, the next waits for <see cref="Answer"/>.</summary>
    private sealed class FailingTopicIds(int failures)
    {
        private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public void Answer() => _answer.TrySetResult();

        public IFactTopicIds Wrap(KafkaOptions options) => new Gate(this, new KafkaFactTopicIds(options));

        private sealed class Gate(FailingTopicIds owner, KafkaFactTopicIds inner) : IFactTopicIds
        {
            public async Task<IReadOnlyDictionary<string, string>> DescribeAsync(IReadOnlyList<string> topics, TimeSpan timeout,
                CancellationToken ct)
            {
                if (Interlocked.Increment(ref owner._calls) <= owner.Failures)
                {
                    throw new KafkaException(ErrorCode.Local_TimedOut);
                }

                await owner._answer.Task.WaitAsync(ct);
                return await inner.DescribeAsync(topics, timeout, ct);
            }

            public void Dispose() => inner.Dispose();
        }

        private int Failures => failures;
    }
}
