using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Facts;

namespace Rpg.Analytics;

/// <summary>
/// Spec game-analytics 5.1: every <c>Analytics:MonitorInterval</c>, the consumer lag per fact topic (the kafka-jobs K9
/// technique: end offsets from the admin client, the group's committed offsets from an unsubscribed consumer, never
/// <c>ListConsumerGroupOffsets</c>), the parked events and the age of the last refresh. Also what readiness reads about Kafka.
/// Since spec analytics-economy 5 (slice 4k) also <c>economy.facts</c> and <c>challenge.facts</c>, each with its own group, and the
/// parked rows of all three consumers.
/// </summary>
public sealed class AnalyticsMonitor(IOptions<KafkaOptions> kafkaOptions, IOptions<AnalyticsOptions> options,
    NpgsqlDataSource dataSource, AnalyticsMigrations migrations, AnalyticsMetrics metrics, TimeProvider clock,
    ILogger<AnalyticsMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>Every watched topic with the group that reads it (both unprefixed); the topic is the gauge's label.</summary>
    public IReadOnlyList<(string Group, string Topic)> Watched { get; } =
    [
        (options.Value.ConsumerGroup, FactTopics.RunActions),
        (options.Value.ConsumerGroup, FactTopics.RunFacts),
        (options.Value.ConsumerGroup, FactTopics.RunVerified),
        (AnalyticsConsumers.EconomyGroup, EconomyFactTopics.EconomyFacts),
        (AnalyticsConsumers.ChallengesGroup, ChallengeFactTopics.ChallengeFacts),
    ];
    private long _kafkaSeenTicks;

    /// <summary>When the broker last answered (readiness: Kafka is up when this is recent).</summary>
    public DateTimeOffset? KafkaSeenAt =>
        Interlocked.Read(ref _kafkaSeenTicks) is var t && t > 0 ? new DateTimeOffset(t, TimeSpan.Zero) : null;

    /// <summary>The last lag read, per unprefixed topic (tests).</summary>
    public IReadOnlyDictionary<string, long> Lag { get; private set; } = new Dictionary<string, long>();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var kafka = kafkaOptions.Value;
        using var admin = new AdminClientBuilder(KafkaClients.Admin(kafka))
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .Build();
        var readers = Watched.Select(w => w.Group).Distinct().ToDictionary(group => group, group =>
            new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig
                {
                    BootstrapServers = kafka.BootstrapServers,
                    GroupId = kafka.Group(group),
                    EnableAutoCommit = false,
                    ClientId = "rpg-analytics-offsets",
                })
                .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
                .SetErrorHandler((_, error) => logger.LogDebug("Kafka offsets reader: {Reason}", error.Reason))
                .Build());
        try
        {
            await LoopAsync(admin, readers, kafka, stoppingToken);
        }
        finally
        {
            foreach (var reader in readers.Values)
            {
                reader.Dispose();
            }
        }
    }

    private async Task LoopAsync(IAdminClient admin, IReadOnlyDictionary<string, IConsumer<Ignore, Ignore>> readers,
        KafkaOptions kafka, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReadLagAsync(admin, readers, kafka);
                Interlocked.Exchange(ref _kafkaSeenTicks, clock.GetUtcNow().UtcTicks);
            }
            catch (Exception ex) when (ex is KafkaException or TimeoutException)
            {
                logger.LogDebug("Consumer lag not read: {Message}", ex.Message);
            }

            try
            {
                await ReadDatabaseAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException
                                       && !stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug("Parked events and refresh age not read: {Message}", ex.Message);
            }

            try
            {
                await Task.Delay(options.Value.MonitorInterval, clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Reads the lag once, each topic against its group's reader (keyed by unprefixed group; also called by tests).</summary>
    public async Task ReadLagAsync(IAdminClient admin, IReadOnlyDictionary<string, IConsumer<Ignore, Ignore>> readers,
        KafkaOptions kafka)
    {
        var metadata = admin.GetMetadata(Timeout);
        var lag = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (group, name) in Watched)
        {
            var reader = readers[group];
            var topic = metadata.Topics.FirstOrDefault(t => t.Topic == kafka.Topic(name) && t.Error.Code == ErrorCode.NoError);
            if (topic is null || topic.Partitions.Count == 0)
            {
                // Missing (not created yet: economy.facts and challenge.facts are their producers' to create, or deleted):
                // nothing to lag behind, no stale backlog.
                lag[name] = 0;
                metrics.SetLag(name, 0);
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
            var committed = await Task.Run(() => reader.Committed(partitions, Timeout));
            var earliestBy = earliest.ResultInfos.ToDictionary(r => r.TopicPartitionOffsetError.Partition.Value,
                r => r.TopicPartitionOffsetError.Offset.Value);
            var committedBy = committed.ToDictionary(p => p.Partition.Value, p => p.Offset.Value);
            long sum = 0;
            foreach (var end in ends.ResultInfos)
            {
                var partition = end.TopicPartitionOffsetError.Partition.Value;
                // A group with no commit starts at the oldest kept message (auto.offset.reset=earliest, G8).
                var from = Math.Max(committedBy.GetValueOrDefault(partition, -1), earliestBy.GetValueOrDefault(partition, 0));
                sum += Math.Max(0, end.TopicPartitionOffsetError.Offset.Value - from);
            }

            lag[name] = sum;
            metrics.SetLag(name, sum);
        }

        Lag = lag;
    }

    private async Task ReadDatabaseAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var tables = AnalyticsMetrics.ParkedTables;
        await using var command = dataSource.CreateCommand(
            $"SELECT (SELECT refreshed_at FROM view_refreshes WHERE id = 1), {string.Join(", ", tables.Select(t => $"(SELECT count(*) FROM {t})"))}");
        await using var row = await command.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);
        metrics.SetRefreshedAt(row.IsDBNull(0) ? null : new DateTimeOffset(row.GetDateTime(0), TimeSpan.Zero));
        for (var i = 0; i < tables.Count; i++)
        {
            metrics.SetParked(tables[i], row.GetInt64(i + 1));   // AE3: the gauge is their sum
        }
    }
}
