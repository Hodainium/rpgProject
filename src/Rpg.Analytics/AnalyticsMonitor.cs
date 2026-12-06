using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Verification;

namespace Rpg.Analytics;

/// <summary>
/// Spec game-analytics 5.1: every <c>Analytics:MonitorInterval</c>, the consumer lag per fact topic (the kafka-jobs K9
/// technique: end offsets from the admin client, the group's committed offsets from an unsubscribed consumer, never
/// <c>ListConsumerGroupOffsets</c>), the parked events and the age of the last refresh. Also what readiness reads about Kafka.
/// </summary>
public sealed class AnalyticsMonitor(IOptions<KafkaOptions> kafkaOptions, IOptions<AnalyticsOptions> options,
    NpgsqlDataSource dataSource, AnalyticsMigrations migrations, AnalyticsMetrics metrics, TimeProvider clock,
    ILogger<AnalyticsMonitor> logger) : BackgroundService
{
    private static readonly string[] TopicNames = [FactTopics.RunActions, FactTopics.RunFacts, FactTopics.RunVerified];
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private long _kafkaSeenTicks;

    /// <summary>When the broker last answered (readiness: Kafka is up when this is recent).</summary>
    public DateTimeOffset? KafkaSeenAt =>
        Interlocked.Read(ref _kafkaSeenTicks) is var t && t > 0 ? new DateTimeOffset(t, TimeSpan.Zero) : null;

    /// <summary>The last lag read, per unprefixed topic (tests).</summary>
    public IReadOnlyDictionary<string, long> Lag { get; private set; } = new Dictionary<string, long>();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var kafka = kafkaOptions.Value;
        using var admin = new AdminClientBuilder(VerifyKafka.Admin(kafka))
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .Build();
        using var reader = new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig
            {
                BootstrapServers = kafka.BootstrapServers,
                GroupId = kafka.Group(options.Value.ConsumerGroup),
                EnableAutoCommit = false,
                ClientId = "rpg-analytics-offsets",
            })
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka offsets reader: {Reason}", error.Reason))
            .Build();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReadLagAsync(admin, reader, kafka);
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

    /// <summary>Reads the lag once (also called by tests).</summary>
    public async Task ReadLagAsync(IAdminClient admin, IConsumer<Ignore, Ignore> reader, KafkaOptions kafka)
    {
        var metadata = admin.GetMetadata(Timeout);
        var lag = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var name in TopicNames)
        {
            var topic = metadata.Topics.FirstOrDefault(t => t.Topic == kafka.Topic(name) && t.Error.Code == ErrorCode.NoError);
            if (topic is null || topic.Partitions.Count == 0)
            {
                metrics.SetLag(name, 0);   // missing (not created yet, or deleted): nothing to lag behind, no stale backlog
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
        await using var command = dataSource.CreateCommand(
            "SELECT (SELECT count(*) FROM parked_events), (SELECT refreshed_at FROM view_refreshes WHERE id = 1)");
        await using var row = await command.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);
        metrics.SetParked(row.GetInt64(0));
        metrics.SetRefreshedAt(row.IsDBNull(1) ? null : new DateTimeOffset(row.GetDateTime(1), TimeSpan.Zero));
    }
}
