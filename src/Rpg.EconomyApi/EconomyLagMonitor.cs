using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Facts;
using Rpg.Hosting.Kafka;

namespace Rpg.EconomyApi;

/// <summary>
/// Spec economy-split 5 (user 2026-12-07): every <c>Monitors:Interval</c>, the lag of Economy's consumer groups,
/// <c>rpg_economy_consumer_lag{group}</c>: rpg-economy-runs on run.verified (the payouts; paused by settlement, which its
/// alert excuses in 4b), rpg-economy-locks on run.facts (never paused, always alerts) and, since spec challenges 5,
/// rpg-economy-grants on challenge.facts (paused by settlement or EconomyGrants:Enabled). The kafka-jobs K9 technique, as
/// Analytics reads it: end offsets from the admin client, each group's committed offsets from an unsubscribed consumer.
/// Every topic is written by an outbox relay without transactions (run.verified and run.facts by Runs', challenge.facts by
/// Challenges'), so no commit marker inflates the lag.
/// </summary>
public sealed class EconomyLagMonitor(IOptions<KafkaOptions> kafkaOptions, IOptions<MonitorOptions> options, EconomyMetrics metrics,
    ILogger<EconomyLagMonitor> logger) : BackgroundService
{
    /// <summary>The groups watched: group name → topic (both unprefixed).</summary>
    public static readonly IReadOnlyList<(string Group, string Topic)> Watched =
    [
        (EconomyRunFacts.Group, FactTopics.RunVerified),
        (RunFactsHandler.LockGroup, FactTopics.RunFacts),
        (ChallengeConsumers.GrantsGroup, ChallengeFactTopics.ChallengeFacts),   // spec challenges 5
    ];

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>The last read, per unprefixed group (tests).</summary>
    public IReadOnlyDictionary<string, long> Lag { get; private set; } = new Dictionary<string, long>();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var kafka = kafkaOptions.Value;
        using var admin = new AdminClientBuilder(KafkaClients.Admin(kafka))
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .Build();
        var readers = Watched.ToDictionary(w => w.Group, w => new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig
            {
                BootstrapServers = kafka.BootstrapServers,
                GroupId = kafka.Group(w.Group),
                EnableAutoCommit = false,
                ClientId = "rpg-economy-offsets",
            })
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka offsets reader: {Reason}", error.Reason))
            .Build());
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ReadLagAsync(admin, readers, kafka);
                }
                catch (Exception ex) when (ex is KafkaException or TimeoutException)
                {
                    logger.LogDebug("Consumer lag not read: {Message}", ex.Message);
                }

                try
                {
                    await Task.Delay(options.Value.Interval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            foreach (var reader in readers.Values)
            {
                reader.Dispose();
            }
        }
    }

    /// <summary>Reads both groups' lag once (also called by tests).</summary>
    public async Task ReadLagAsync(IAdminClient admin, IReadOnlyDictionary<string, IConsumer<Ignore, Ignore>> readers, KafkaOptions kafka)
    {
        var metadata = admin.GetMetadata(Timeout);
        var lag = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (group, name) in Watched)
        {
            var topic = metadata.Topics.FirstOrDefault(t => t.Topic == kafka.Topic(name) && t.Error.Code == ErrorCode.NoError);
            if (topic is null || topic.Partitions.Count == 0)
            {
                lag[group] = 0;   // missing (not created yet): nothing to lag behind
                metrics.SetConsumerLag(group, 0);
                continue;
            }

            var partitions = topic.Partitions.Select(p => new TopicPartition(topic.Topic, new Partition(p.PartitionId))).ToList();
            var ends = await admin.ListOffsetsAsync(partitions.Select(tp => new TopicPartitionOffsetSpec
            {
                TopicPartition = tp, OffsetSpec = OffsetSpec.Latest(),
            }), new ListOffsetsOptions { RequestTimeout = Timeout });
            var earliest = await admin.ListOffsetsAsync(partitions.Select(tp => new TopicPartitionOffsetSpec
            {
                TopicPartition = tp, OffsetSpec = OffsetSpec.Earliest(),
            }), new ListOffsetsOptions { RequestTimeout = Timeout });
            var committed = await Task.Run(() => readers[group].Committed(partitions, Timeout));
            var earliestBy = earliest.ResultInfos.ToDictionary(r => r.TopicPartitionOffsetError.Partition.Value,
                r => r.TopicPartitionOffsetError.Offset.Value);
            var committedBy = committed.ToDictionary(p => p.Partition.Value, p => p.Offset.Value);
            long sum = 0;
            foreach (var end in ends.ResultInfos)
            {
                var partition = end.TopicPartitionOffsetError.Partition.Value;
                // A group with no commit starts at the oldest kept message (auto.offset.reset=earliest).
                var from = Math.Max(committedBy.GetValueOrDefault(partition, -1), earliestBy.GetValueOrDefault(partition, 0));
                sum += Math.Max(0, end.TopicPartitionOffsetError.Offset.Value - from);
            }

            lag[group] = sum;
            metrics.SetConsumerLag(group, sum);
        }

        Lag = lag;
    }
}
