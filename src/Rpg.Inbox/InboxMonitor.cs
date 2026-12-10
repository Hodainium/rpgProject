using System.Globalization;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Facts;

namespace Rpg.Inbox;

/// <summary>
/// The Inbox's housekeeping, every <c>Inbox:MonitorInterval</c> (spec player-inbox 3.5, 5, I12):
/// <list type="bullet">
/// <item>creates <c>inbox.dlq</c> when it is missing (1 partition, 30 days, as <c>economy.dlq</c>): the Inbox owns it, nobody else
/// knows it exists;</item>
/// <item>reads <c>rpg_inbox_consumer_lag{group}</c> (the kafka-jobs K9 technique, as Economy's lag monitor: end offsets from the
/// admin client, the group's committed offsets from an unsubscribed consumer) and the parked rows;</item>
/// <item>every <c>Inbox:SweepInterval</c>, deletes acknowledged prompts older than <c>Inbox:PromptRetention</c> and processed-event
/// rows older than <c>Inbox:ProcessedRetention</c>.</item>
/// </list>
/// Every step is best effort: a failure is logged and tried again at the next tick.
/// </summary>
public sealed class InboxMonitor(IOptions<KafkaOptions> kafkaOptions, IOptions<InboxOptions> options, NpgsqlDataSource dataSource,
    InboxMigrations migrations, InboxStore store, InboxMetrics metrics, TimeProvider clock, ILogger<InboxMonitor> logger)
    : BackgroundService
{
    /// <summary>The groups watched: group name → topic (both unprefixed); spec challenges 5 adds the challenge group.</summary>
    public static readonly IReadOnlyList<(string Group, string Topic)> Watched =
    [
        (InboxConsumers.EconomyGroup, EconomyFactTopics.EconomyFacts),
        (InboxConsumers.ChallengesGroup, ChallengeFactTopics.ChallengeFacts),
    ];

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DeadLetterRetention = TimeSpan.FromDays(30);

    private bool _deadLetterReady;
    private DateTimeOffset _nextSweep = DateTimeOffset.MinValue;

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
                ClientId = "rpg-inbox-offsets",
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
            if (!_deadLetterReady)
            {
                await EnsureDeadLetterAsync(admin, kafka);
                _deadLetterReady = true;
            }

            await ReadLagAsync(admin, readers, kafka);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Best effort, whatever failed: an escaped exception would stop the host (review round 3).
            logger.LogDebug("Kafka not read: {Message}", ex.Message);
        }

        try
        {
            await migrations.EnsureMigratedAsync(ct);
            await using (var parked = dataSource.CreateCommand("SELECT count(*) FROM inbox_parked_events"))
            {
                metrics.SetParked((long)(await parked.ExecuteScalarAsync(ct))!);
            }

            if (clock.GetUtcNow() >= _nextSweep)
            {
                var swept = await store.SweepAsync(options.Value.PromptRetention, clock.GetUtcNow(), ct);
                var processed = await store.SweepProcessedAsync(options.Value.ProcessedRetention, clock.GetUtcNow(), ct);
                _nextSweep = clock.GetUtcNow() + options.Value.SweepInterval;
                if (swept + processed > 0)
                {
                    logger.LogInformation("Deleted {Prompts} acknowledged prompt(s) and {Processed} processed-event row(s) past their retention",
                        swept, processed);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug("Inbox gauges or sweep not done: {Message}", ex.Message);
        }
    }

    private async Task EnsureDeadLetterAsync(IAdminClient admin, KafkaOptions kafka)
    {
        var name = kafka.Topic(InboxConsumers.DeadLetter);
        if (admin.GetMetadata(name, Timeout).Topics.Any(t => t.Topic == name && t.Error.Code == ErrorCode.NoError))
        {
            return;
        }

        try
        {
            await admin.CreateTopicsAsync([
                new TopicSpecification
                {
                    Name = name, NumPartitions = 1, ReplicationFactor = kafka.ReplicationFactor,
                    Configs = new Dictionary<string, string>
                    {
                        ["retention.ms"] = ((long)DeadLetterRetention.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
                    },
                },
            ], new CreateTopicsOptions { RequestTimeout = Timeout });
            logger.LogInformation("Created {Topic}", name);
        }
        catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code is ErrorCode.TopicAlreadyExists or ErrorCode.NoError))
        {
            // Another replica made it first.
        }
    }

    /// <summary>Reads the groups' lag once (also called by tests).</summary>
    public async Task ReadLagAsync(IAdminClient admin, IReadOnlyDictionary<string, IConsumer<Ignore, Ignore>> readers, KafkaOptions kafka)
    {
        var metadata = admin.GetMetadata(Timeout);
        var lag = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (group, name) in Watched)
        {
            var topic = metadata.Topics.FirstOrDefault(t => t.Topic == kafka.Topic(name) && t.Error.Code == ErrorCode.NoError);
            if (topic is null || topic.Partitions.Count == 0)
            {
                lag[group] = 0;   // missing (Economy has not created it yet): nothing to lag behind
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
