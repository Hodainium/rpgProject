using System.Diagnostics;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Rpg.Contracts.Facts;
using Rpg.Hosting.Tests.Infrastructure;

namespace Rpg.Hosting.Tests.Tiered;

/// <summary>
/// Spec tiered-storage F2 through the services' own consumer: while the store is away, a fetch of old facts fails in the middle of a batch that
/// already holds facts from another partition. Those must be handled, not dropped: the client's position is past them, so nothing would
/// read them again.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class TieredReplayTests(StackFixture stack, TieredKafka kafka) : IClassFixture<TieredKafka>
{
    [Fact]
    public async Task StoreDown_DuringAReplay_TheHostSkipsNothing()
    {
        const string prefix = "host.";
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = kafka.Bootstrap }).Build())
        {
            await admin.CreateTopicsAsync([Topic(FactTopics.RunFacts, localMs: "1000"), Topic(FactTopics.RunActions, localMs: "86400000")]);
        }

        await LedgerService.ProduceAsync(kafka.Bootstrap, prefix, FactTopics.RunFacts, Messages(50));
        await kafka.WaitUntilOnlyInStoreAsync(@"host\.run\.facts");
        await kafka.Store.StopAsync(TestContext.Current.CancellationToken);

        // Batches gather for 5 s while new facts keep coming, so one is always under way when a fetch of the old facts fails.
        await using var service = new LedgerService(stack, await stack.NewDatabaseAsync(), prefix, watermark: true,
            topics: [FactTopics.RunFacts, FactTopics.RunActions], bootstrap: kafka.Bootstrap, batchWait: TimeSpan.FromSeconds(5));
        await service.MigrateAsync();
        await service.StartAsync();
        var live = 0;
        try
        {
            for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(45); live += 5)
            {
                await LedgerService.ProduceAsync(kafka.Bootstrap, prefix, FactTopics.RunActions, Messages(5));
                await Task.Delay(200, TestContext.Current.CancellationToken);
            }

            Assert.True(await kafka.MetricAsync("kafka_server_brokertopicmetrics_remotefetcherrors_total", prefix + FactTopics.RunFacts) > 0, "no fetch failed");
            await Eventually.TrueAsync(async () => await service.CountAsync($"SELECT count(*) FROM ledger WHERE topic = '{FactTopics.RunActions}'") == live,
                $"the {live} new facts are stored while the store is away");
            Assert.Equal(0, await service.CountAsync($"SELECT count(*) FROM ledger WHERE topic = '{FactTopics.RunFacts}'"));
        }
        finally
        {
            await kafka.Store.StartAsync(TestContext.Current.CancellationToken);
        }

        await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger") == live + 50, "every fact is stored once the store is back",
            TimeSpan.FromMinutes(2));

        TopicSpecification Topic(string name, string localMs) => new()
        {
            Name = prefix + name, NumPartitions = 1, ReplicationFactor = 1,
            Configs = new Dictionary<string, string>
            {
                ["remote.storage.enable"] = "true", ["local.retention.ms"] = localMs, ["retention.ms"] = "-1", ["segment.ms"] = "86400000",
            },
        };
    }

    private static List<Message<byte[], byte[]>> Messages(int count) =>
        [.. Enumerable.Range(0, count).Select(i => LedgerService.Message(Guid.NewGuid(), "one", $"v{i}"))];
}
