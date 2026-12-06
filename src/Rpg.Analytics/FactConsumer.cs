using System.Diagnostics;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Facts;
using Rpg.Verification;

namespace Rpg.Analytics;

/// <summary>
/// Spec game-analytics G8: the one consumer of group <c>rpg-analytics</c> on the three fact topics, from the earliest offset.
/// One thread owns the consumer and projects a batch between polls, so a rebalance (delivered inside a poll) never interrupts
/// a projection transaction.
/// <list type="bullet">
/// <item>A poll batch (up to <c>MaxBatch</c> messages, or what arrived within <c>BatchWait</c> of the first) is projected in
/// one transaction; then the offsets of every partition in it that is still assigned are committed (manual, as K6).</item>
/// <item>A batch failing for any reason but <b>down</b> is retried message by message, each in its own transaction: a poison
/// message parks (at once, or after <c>MaxAttempts</c>), the rest commit.</item>
/// <item><b>Down</b> (Postgres unreachable, G8's list): every assigned partition is paused, the unfinished messages are held
/// in memory and retried whole after a backoff (1 s doubling to 30 s); the loop keeps polling (heartbeats, rebalances), and
/// resumes every partition once the retry commits. Nothing is parked or skipped.</item>
/// <item>Revoked or lost partitions: their messages leave the batch being gathered or held, and no offset is committed for
/// them; the next owner reads from the last committed offset, and <c>processed_events</c> drops what was projected twice.</item>
/// </list>
/// </summary>
public sealed class FactConsumer(IOptions<KafkaOptions> kafkaOptions, IOptions<AnalyticsOptions> options, FactProjector projector,
    FactParking parking, AnalyticsMetrics metrics, TimeProvider clock, ILogger<FactConsumer> logger) : BackgroundService
{
    private static readonly string[] TopicNames = [FactTopics.RunActions, FactTopics.RunFacts, FactTopics.RunVerified];

    private readonly object _gate = new();
    private readonly HashSet<TopicPartition> _assigned = [];
    private readonly Dictionary<string, string> _nameOf = new(StringComparer.Ordinal);
    private List<FactMessage> _gathering = [];
    private List<FactMessage>? _held;   // down: the unfinished messages, retried whole
    private DateTimeOffset _retryAt;
    private TimeSpan _backoff;
    private volatile bool _paused;

    /// <summary>True while a down failure holds a batch and every partition is paused (tests, readiness detail).</summary>
    public bool Paused => _paused;

    /// <summary>Partitions currently assigned to this member (tests).</summary>
    public IReadOnlyCollection<TopicPartition> Assigned
    {
        get
        {
            lock (_gate)
            {
                return [.. _assigned];
            }
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.ConsumerEnabled)
        {
            logger.LogInformation("The fact consumer is off (Analytics:ConsumerEnabled)");
            return Task.CompletedTask;
        }

        // A dedicated thread: Consume blocks, and the loop owns the consumer.
        return Task.Factory.StartNew(() => Run(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    private async Task Run(CancellationToken ct)
    {
        var kafka = kafkaOptions.Value;
        foreach (var name in TopicNames)
        {
            _nameOf[kafka.Topic(name)] = name;
        }

        _backoff = options.Value.DownBackoffStart;
        var config = VerifyKafka.Consumer(kafka, options.Value.ConsumerGroup, instanceId: null, clientId: "rpg-analytics");
        using var consumer = new ConsumerBuilder<byte[]?, byte[]?>(config)
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka consumer: {Reason}", error.Reason))
            .SetPartitionsAssignedHandler((_, partitions) => OnAssigned(partitions))
            .SetPartitionsRevokedHandler((_, partitions) => OnRemoved(partitions.Select(p => p.TopicPartition), "revoked"))
            .SetPartitionsLostHandler((_, partitions) => OnRemoved(partitions.Select(p => p.TopicPartition), "lost"))
            .Build();
        consumer.Subscribe(TopicNames.Select(kafka.Topic));
        logger.LogInformation("Consuming {Topics} as group {Group}", string.Join(", ", TopicNames.Select(kafka.Topic)),
            kafka.Group(options.Value.ConsumerGroup));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await StepAsync(consumer, ct);
                }
                catch (ConsumeException ex) when (!ex.Error.IsFatal)
                {
                    // A topic not created yet (the API creates them), a broker restart: librdkafka recovers by itself.
                    logger.LogDebug("Consume: {Reason}", ex.Error.Reason);
                    await Task.Delay(TimeSpan.FromMilliseconds(500), clock, ct);
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Stopping (a projection cut short by the stop token rolls back; its messages are re-read by the next owner).
        }
        finally
        {
            try
            {
                consumer.Close();   // leaves the group at once; uncommitted messages are re-read by the next owner
            }
            catch (KafkaException ex)
            {
                logger.LogDebug("Closing the consumer: {Reason}", ex.Error.Reason);
            }
        }
    }

    private async Task StepAsync(IConsumer<byte[]?, byte[]?> consumer, CancellationToken ct)
    {
        if (_held is not null)
        {
            PollWhilePaused(consumer, _retryAt);
            if (clock.GetUtcNow() >= _retryAt)
            {
                var held = _held;
                _held = null;
                await ProcessAsync(consumer, held, ct);   // down again: it holds again, with a longer backoff
                if (_held is null)
                {
                    lock (_gate)
                    {
                        consumer.Resume(_assigned);
                    }

                    _paused = false;
                    _backoff = options.Value.DownBackoffStart;
                    logger.LogInformation("The analytics database is back: resumed every partition");
                }
            }

            return;
        }

        var first = consumer.Consume(TimeSpan.FromMilliseconds(500));
        if (first?.Message is null)
        {
            return;   // nothing new (or an end-of-partition event)
        }

        lock (_gate)
        {
            _gathering = [FactMessage.From(first, NameOf(first.Topic))];
        }

        var deadline = clock.GetUtcNow() + options.Value.BatchWait;
        while (_gathering.Count < options.Value.MaxBatch)
        {
            var left = deadline - clock.GetUtcNow();
            if (left <= TimeSpan.Zero)
            {
                break;
            }

            var next = consumer.Consume(left);
            if (next?.Message is null)
            {
                break;
            }

            lock (_gate)
            {
                if (_assigned.Contains(next.TopicPartition))
                {
                    _gathering.Add(FactMessage.From(next, NameOf(next.Topic)));
                }
            }
        }

        List<FactMessage> batch;
        lock (_gate)
        {
            batch = _gathering;   // a revoke while gathering already removed its partitions' messages
            _gathering = [];
        }

        await ProcessAsync(consumer, batch, ct);
    }

    /// <summary>Projects a batch (G8): whole first, then one by one; a down failure holds what is unfinished.</summary>
    private async Task ProcessAsync(IConsumer<byte[]?, byte[]?> consumer, List<FactMessage> batch, CancellationToken ct)
    {
        if (batch.Count == 0)
        {
            return;
        }

        metrics.BatchSize(batch.Count);
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var span = StartSpan(batch);
            var results = await projector.ProjectBatchAsync(batch, ct);
            metrics.Process("batch", Stopwatch.GetElapsedTime(started));
            Done(batch, results);
            Commit(consumer, batch);
            return;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && FactFailure.Classify(ex, ct) == FailureClass.Down)
        {
            Hold(consumer, batch, ex);
            return;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("A batch of {Count} failed ({Message}): retrying it message by message", batch.Count, ex.Message);
        }

        // Message by message can take long (attempts, delays, parking): the partitions are paused and polled between
        // messages, so the member stays inside max.poll.interval.ms and rebalances are served; resumed at the end.
        lock (_gate)
        {
            consumer.Pause(_assigned);
        }

        for (var i = 0; i < batch.Count; i++)
        {
            PollWhilePaused(consumer, clock.GetUtcNow());
            var message = batch[i];
            var attempts = 0;
            while (true)
            {
                attempts++;
                started = Stopwatch.GetTimestamp();
                try
                {
                    using var span = StartSpan([message]);
                    var results = await projector.ProjectBatchAsync([message], ct);
                    metrics.Process("single", Stopwatch.GetElapsedTime(started));
                    Done([message], results);
                    break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    var kind = FactFailure.Classify(ex, ct);
                    if (kind == FailureClass.Down)
                    {
                        Commit(consumer, batch[..i]);
                        Hold(consumer, batch[i..], ex);
                        return;
                    }

                    if (kind == FailureClass.PoisonAfterAttempts && attempts < options.Value.MaxAttempts)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(100 * attempts), clock, ct);
                        continue;
                    }

                    try
                    {
                        await parking.ParkAsync(message, $"{ex.GetType().Name}: {ex.Message}", attempts, ct);
                        metrics.Event(message.Name, message.Type ?? "unknown", FactResults.Parked);
                    }
                    catch (Exception parkFailure) when (!ct.IsCancellationRequested)
                    {
                        // The backstop: parking needs Postgres. During an outage the message is down, not parked; a park that
                        // fails for any other reason holds too (logged as an error, the lag alert fires): never skipped, and
                        // never an exception out of the loop, which would stop the host.
                        if (FactFailure.Classify(parkFailure, ct) != FailureClass.Down)
                        {
                            logger.LogError(parkFailure, "Parking {EventId} failed: holding its partition until it can be parked",
                                message.EventId);
                        }

                        Commit(consumer, batch[..i]);
                        Hold(consumer, batch[i..], parkFailure);
                        return;
                    }

                    break;
                }
            }
        }

        Commit(consumer, batch);
        if (!_paused)   // while held (down), the held path resumes once the batch is through
        {
            lock (_gate)
            {
                consumer.Resume(_assigned);
            }
        }
    }

    private void Done(IReadOnlyList<FactMessage> batch, IReadOnlyList<string> results)
    {
        var now = clock.GetUtcNow();
        for (var i = 0; i < batch.Count; i++)
        {
            var message = batch[i];
            metrics.Event(message.Name, message.Type ?? "unknown", results[i]);
            if (results[i] == FactResults.Processed && message.OccurredAt is { } occurred)
            {
                metrics.EndToEnd(message.Name, now - occurred);
            }
        }
    }

    /// <summary>Down (G8): pause every assigned partition, keep the unfinished messages, retry them after the backoff.</summary>
    private void Hold(IConsumer<byte[]?, byte[]?> consumer, List<FactMessage> unfinished, Exception cause)
    {
        lock (_gate)
        {
            _held = unfinished.Where(m => _assigned.Contains(m.TopicPartition)).ToList();
            consumer.Pause(_assigned);
        }

        _paused = true;
        _retryAt = clock.GetUtcNow() + _backoff;
        logger.LogWarning("The analytics database is down ({Message}): paused every partition, holding {Count} message(s), retry in {Backoff}",
            cause.Message, _held.Count, _backoff);
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, options.Value.DownBackoffMax.Ticks));
    }

    /// <summary>
    /// Polls while paused, for heartbeats and rebalances. A message can still arrive from a partition assigned since the pause
    /// (or one librdkafka had fetched already): its partition is paused and rewound to it, so it is read again on resume.
    /// </summary>
    private void PollWhilePaused(IConsumer<byte[]?, byte[]?> consumer, DateTimeOffset until)
    {
        var wait = until - clock.GetUtcNow();
        var result = consumer.Consume(wait < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10)
            : wait > TimeSpan.FromMilliseconds(500) ? TimeSpan.FromMilliseconds(500) : wait);
        lock (_gate)
        {
            consumer.Pause(_assigned);
        }

        if (result?.Message is not null)
        {
            consumer.Seek(result.TopicPartitionOffset);
        }
    }

    /// <summary>Commits, per partition still assigned, the offset after the last message of the batch.</summary>
    private void Commit(IConsumer<byte[]?, byte[]?> consumer, IEnumerable<FactMessage> done)
    {
        List<TopicPartitionOffset> offsets;
        lock (_gate)
        {
            offsets = done.GroupBy(m => m.TopicPartition)
                .Where(g => _assigned.Contains(g.Key))
                .Select(g => new TopicPartitionOffset(g.Key, new Offset(g.Max(m => m.Offset) + 1)))
                .ToList();
        }

        if (offsets.Count == 0)
        {
            return;
        }

        try
        {
            consumer.Commit(offsets);
        }
        catch (KafkaException ex)
        {
            // A lost partition: its new owner projects those messages again, and processed_events drops them (G8).
            metrics.CommitFailure();
            logger.LogWarning("The offset commit failed ({Reason}): the next owner re-reads those messages", ex.Error.Reason);
        }
    }

    private void OnAssigned(List<TopicPartition> partitions)
    {
        lock (_gate)
        {
            _assigned.UnionWith(partitions);
        }

        logger.LogInformation("Assigned {Partitions}", string.Join(", ", partitions));
    }

    /// <summary>Revoked (cooperative: only the moved partitions) or lost: their messages leave the batch, uncommitted.</summary>
    private void OnRemoved(IEnumerable<TopicPartition> partitions, string how)
    {
        var removed = partitions.ToHashSet();
        lock (_gate)
        {
            _assigned.ExceptWith(removed);
            _gathering = _gathering.Where(m => !removed.Contains(m.TopicPartition)).ToList();
            _held = _held?.Where(m => !removed.Contains(m.TopicPartition)).ToList();
        }

        logger.LogInformation("Partitions {How}: {Partitions}", how, string.Join(", ", removed));
    }

    private string NameOf(string topic) => _nameOf.GetValueOrDefault(topic, topic);

    /// <summary>
    /// The consumer span <c>analytics.project</c>, a child of the change's trace when the (first) message carries a
    /// <c>traceparent</c> (spec 5.2: upload, relay, projection in one trace).
    /// </summary>
    private static Activity? StartSpan(IReadOnlyList<FactMessage> batch)
    {
        ActivityContext.TryParse(batch[0].Header(FactTopics.TraceParentHeader), null, out var parent);
        var span = AnalyticsMetrics.Source.StartActivity("analytics.project", ActivityKind.Consumer, parent);
        span?.SetTag("messaging.system", "kafka");
        span?.SetTag("messaging.batch.message_count", batch.Count);
        return span;
    }
}
