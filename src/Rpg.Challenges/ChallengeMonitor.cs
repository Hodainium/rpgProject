using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Hosting.Outbox;

namespace Rpg.Challenges;

/// <summary>
/// The Challenges service's gauges, every <c>Challenges:MonitorInterval</c> (spec challenges 5): <c>rpg_challenge_consumer_lag{group}</c>
/// (the kafka-jobs K9 technique, as Economy's and the Inbox's monitors: end offsets from the admin client, the group's committed
/// offsets from an unsubscribed consumer), the parked rows and the outbox (<c>rpg_outbox_*</c>). Best effort: a failure is logged
/// and tried again at the next tick.
/// </summary>
public sealed class ChallengeMonitor(IOptions<KafkaOptions> kafkaOptions, IOptions<ChallengeOptions> options, NpgsqlDataSource dataSource,
    ChallengeMigrations migrations, OutboxStore outbox, ChallengeMetrics metrics, TimeProvider clock, ILogger<ChallengeMonitor> logger)
    : BackgroundService
{
    /// <summary>The groups watched: group name → topic (both unprefixed).</summary>
    public static readonly IReadOnlyList<(string Group, string Topic)> Watched = [(ChallengeConsumers.Group, FactTopics.RunVerified)];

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
                ClientId = "rpg-challenges-offsets",
            })
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka offsets reader: {Reason}", error.Reason))
            .Build());
        try
        {
            using var timer = new PeriodicTimer(options.Value.MonitorInterval);
            do
            {
                await TickAsync(admin, readers, kafka, stoppingToken);
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
        finally
        {
            foreach (var reader in readers.Values)
            {
                reader.Dispose();
            }
        }
    }

    private async Task TickAsync(IAdminClient admin, IReadOnlyDictionary<string, IConsumer<Ignore, Ignore>> readers, KafkaOptions kafka,
        CancellationToken ct)
    {
        try
        {
            await ReadLagAsync(admin, readers, kafka);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug("Kafka not read: {Message}", ex.Message);   // best effort: an escaped exception would stop the host
        }

        try
        {
            await migrations.EnsureMigratedAsync(ct);
            await using (var parked = dataSource.CreateCommand("SELECT count(*) FROM challenge_parked_events"))
            {
                metrics.SetParked((long)(await parked.ExecuteScalarAsync(ct))!);
            }

            var stats = (await outbox.StatsAsync(clock.GetUtcNow(), ct)).FirstOrDefault(x => x.Destination == OutboxDestination.Kafka);
            metrics.SetOutbox(stats?.Pending ?? 0, stats?.OldestAge ?? 0, stats?.DeadLettered ?? 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug("Challenges gauges not counted: {Message}", ex.Message);
        }
    }

    /// <summary>Reads the group's lag once.</summary>
    private async Task ReadLagAsync(IAdminClient admin, IReadOnlyDictionary<string, IConsumer<Ignore, Ignore>> readers, KafkaOptions kafka)
    {
        var metadata = admin.GetMetadata(Timeout);
        var lag = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (group, name) in Watched)
        {
            var topic = metadata.Topics.FirstOrDefault(t => t.Topic == kafka.Topic(name) && t.Error.Code == ErrorCode.NoError);
            if (topic is null || topic.Partitions.Count == 0)
            {
                lag[group] = 0;   // missing (Runs has not created it yet): nothing to lag behind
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
