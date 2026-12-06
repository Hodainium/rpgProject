using System.Diagnostics;
using Confluent.Kafka;
using Rpg.Contracts.Battle;
using Rpg.Verification;

namespace Rpg.VerifierWorker;

/// <summary>
/// The retry tiers (spec kafka-jobs K4, 2 step 7): one consumer per worker process, subscribed to
/// <c>verify.steps.retry.{5s,30s,120s}</c> in the group <c>rpg-verifier-retry</c> (dynamic membership: no long jobs, so a
/// graceful stop hands over at once). Kafka has no delayed delivery: each topic holds one delay, so due times are ordered
/// within a partition and only the head is ever waited on. A head not yet due (<c>x-not-before</c>) pauses its partition
/// until then (the other partitions, of any tier, keep moving); a due one is produced unchanged to <c>verify.steps</c>
/// (same key, so the same partition as the first attempt), the delivery report awaited, then its offset committed. It never
/// runs Godot. A failed produce or commit seeks back and reads the message again after 1 s (a duplicate on
/// <c>verify.steps</c> is harmless: F13).
/// </summary>
public sealed class RetryRelay(WorkerKafka kafka, WorkerMetrics metrics, ILogger<RetryRelay> logger) : BackgroundService
{
    private static readonly TimeSpan PollTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RereadPause = TimeSpan.FromSeconds(1);

    private readonly HashSet<TopicPartition> _assigned = [];
    private readonly Dictionary<TopicPartition, DateTimeOffset> _resumeAt = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await kafka.EnsureTopicsAsync(stoppingToken);
            await Task.Factory.StartNew(() => Loop(stoppingToken), CancellationToken.None, TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
        catch (OperationCanceledException)
        {
            // Stopped before it started.
        }
    }

    private void Loop(CancellationToken stoppingToken)
    {
        var tierOf = VerifyTopics.RetryTiers.ToDictionary(t => kafka.Topic(t.Topic), t => t.Topic[(t.Topic.LastIndexOf('.') + 1)..]);
        var config = KafkaClients.Consumer(kafka.Options, VerifyTopics.RetryGroup, instanceId: null, "rpg-verifier-retry");
        using var consumer = new ConsumerBuilder<string, byte[]>(config)
            .SetPartitionsAssignedHandler((_, partitions) =>
            {
                foreach (var tp in partitions)
                {
                    _assigned.Add(tp);
                    _resumeAt.Remove(tp);
                }
            })
            .SetPartitionsRevokedHandler((_, partitions) => Forget(partitions.Select(p => p.TopicPartition)))
            .SetPartitionsLostHandler((_, partitions) => Forget(partitions.Select(p => p.TopicPartition)))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka retry consumer: {Reason}", error.Reason))
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .Build();
        consumer.Subscribe(tierOf.Keys);
        logger.LogInformation("Retry relay holding {Topics}", string.Join(", ", tierOf.Keys));
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var (paused, _) in _resumeAt.Where(kv => kv.Value <= now).ToList())
                {
                    _resumeAt.Remove(paused);
                    if (_assigned.Contains(paused))
                    {
                        consumer.Resume([paused]);
                    }
                }

                var result = consumer.Consume(PollTimeout);
                if (result?.Message is null || !_assigned.Contains(result.TopicPartition) || _resumeAt.ContainsKey(result.TopicPartition))
                {
                    continue;   // nothing, or fetched before a pause or a revoke took effect
                }

                var tp = result.TopicPartition;
                var due = VerifyKafka.NotBefore(result.Message.Headers) ?? DateTimeOffset.MinValue;
                if (due > DateTimeOffset.UtcNow)
                {
                    Hold(consumer, tp, result.Offset, due);
                    continue;
                }

                try
                {
                    kafka.Producer.ProduceAsync(kafka.Topic(VerifyTopics.Steps),
                            WorkerKafka.Message(result.Message.Key, result.Message.Value, result.Message.Headers))
                        .GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is KafkaException)
                {
                    logger.LogWarning("Retry {Partition}@{Offset} not moved back ({Message}); trying again", tp.Partition.Value,
                        result.Offset.Value, ex.Message);
                    Hold(consumer, tp, result.Offset, DateTimeOffset.UtcNow + RereadPause);
                    continue;
                }

                if (tierOf.TryGetValue(tp.Topic, out var tier))
                {
                    metrics.RetryHold(tier, DateTimeOffset.UtcNow - result.Message.Timestamp.UtcDateTime);
                }

                try
                {
                    consumer.Commit([new TopicPartitionOffset(tp, result.Offset + 1)]);
                }
                catch (KafkaException ex)
                {
                    // F13: produced but not committed; read again, produced again, found decided or counted once more.
                    metrics.CommitFailure();
                    logger.LogWarning("Retry offset commit failed ({Message}); the message will be read again", ex.Message);
                    Hold(consumer, tp, result.Offset, DateTimeOffset.UtcNow + RereadPause);
                }
            }

            consumer.Close();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The retry relay's poll loop failed");
            throw;
        }
    }

    private void Hold(IConsumer<string, byte[]> consumer, TopicPartition tp, Offset offset, DateTimeOffset until)
    {
        consumer.Seek(new TopicPartitionOffset(tp, offset));
        consumer.Pause([tp]);
        _resumeAt[tp] = until;
    }

    private void Forget(IEnumerable<TopicPartition> partitions)
    {
        foreach (var tp in partitions)
        {
            _assigned.Remove(tp);
            _resumeAt.Remove(tp);
        }
    }
}
