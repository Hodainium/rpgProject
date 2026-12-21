using System.Diagnostics;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Hosting.Kafka;
using Rpg.Hosting.Migrations;

namespace Rpg.Hosting.Facts;

/// <summary>
/// What a service does with consumed facts (spec economy-split E14): the one piece of a fact consumer that is its own.
/// Results are <see cref="FactResults"/> values (or the service's own small fixed set: they become a metric label).
/// </summary>
public interface IFactHandler
{
    /// <summary>
    /// Handles a batch in one transaction of the service's database and returns each message's result, in order. Throws as a
    /// whole: the host then retries the batch message by message (G8).
    /// </summary>
    Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, CancellationToken ct);

    /// <summary>
    /// The host's call (spec data-retention DR6): the batch with its group's <paramref name="watermark"/>, which the handler opens in
    /// its batch transaction (<see cref="IFactWatermark.BeginAsync"/>), skipping what it names applied and raising it before the
    /// commit. A handler without one (Runs' verdicts, guarded by the step's own state) keeps this default. A direct call of the
    /// two-argument overload (tests) has no watermark.
    /// </summary>
    Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, IFactWatermark watermark, CancellationToken ct) =>
        HandleBatchAsync(batch, ct);

    /// <summary>
    /// Handles one message inside the caller's transaction (the redrive). <see cref="FactHandled.AfterCommit"/>, when set, runs
    /// once the caller has committed (best-effort side effects, such as analytics' leaderboards in Redis).
    /// </summary>
    Task<FactHandled> HandleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct);
}

/// <param name="Result">What became of the message (a <see cref="FactResults"/> value).</param>
/// <param name="AfterCommit">Runs after the caller's commit, on the same connection; null = nothing.</param>
public sealed record FactHandled(string Result, Func<NpgsqlConnection, CancellationToken, Task>? AfterCommit = null);

/// <summary>
/// A consumer's instruments. Each service keeps its own metric names (Analytics: <c>rpg_analytics_*</c>), so moving the loop
/// changed no dashboard. Labels are topic, fact type, result and mode: small fixed sets.
/// </summary>
public interface IFactConsumerMetrics
{
    /// <param name="topic">The unprefixed topic name.</param>
    void Event(string topic, string type, string result);

    /// <param name="mode">batch | single.</param>
    void Process(string mode, TimeSpan elapsed);

    void BatchSize(int messages);

    void EndToEnd(string topic, TimeSpan delay);

    void CommitFailure();

    void DlqFailure();

    /// <summary>
    /// The rows in the parked table. The host does not count them when it parks: the service's own monitor polls its table
    /// (analytics: <c>AnalyticsMonitor</c>); the redrive sets it after each run.
    /// </summary>
    void SetParked(long rows);
}

/// <summary>
/// One fact consumer's configuration (spec economy-split E14), built by the service from its own options. Generic so that
/// several consumers can live in one process, each with its own settings, parking and redrive.
/// </summary>
public sealed class FactConsumerSettings<THandler> where THandler : IFactHandler
{
    /// <summary>A short name for logs ("analytics": "the analytics database is down").</summary>
    public required string Name { get; init; }

    /// <summary>The consumer group, unprefixed (<c>Kafka:TopicPrefix</c> is put before it).</summary>
    public required string ConsumerGroup { get; init; }

    /// <summary>The topics, unprefixed.</summary>
    public required IReadOnlyList<string> Topics { get; init; }

    /// <summary>The Kafka client id of the consumer.</summary>
    public required string ClientId { get; init; }

    /// <summary>The service's database: parking and the redrive write it.</summary>
    public required NpgsqlDataSource DataSource { get; init; }

    /// <summary>The service's migrations, run before parking or a redrive touches the database.</summary>
    public required EmbeddedMigrationRunner Migrations { get; init; }

    public required IFactConsumerMetrics Metrics { get; init; }

    /// <summary>The table parked messages go to (the shape of analytics' <c>parked_events</c>, migration 0001).</summary>
    public string ParkedTable { get; init; } = "parked_events";

    /// <summary>
    /// Spec data-retention DR6: the table of the group's applied-offset watermarks (<c>&lt;prefix&gt;_consumer_offsets</c>), read and
    /// written by <see cref="FactWatermark{THandler}"/> in the handler's transaction. Null: no watermark (a consumer whose every effect
    /// is guarded by its own state, as Runs' verdicts by the step's status).
    /// </summary>
    public string? OffsetsTable { get; init; }

    /// <summary>
    /// Spec topic-ids TI3: where the host learns its topics' ids, built once per host and only with an <see cref="OffsetsTable"/>
    /// (TI8). Null: Kafka's admin API (<see cref="KafkaFactTopicIds"/>). Tests swap in one that fails.
    /// </summary>
    public Func<KafkaOptions, IFactTopicIds>? TopicIds { get; init; }

    /// <summary>The topic a parked message's copy goes to (unprefixed).</summary>
    public required string DeadLetterTopic { get; init; }

    /// <summary>The Kafka client id of the dead-letter producer.</summary>
    public required string DeadLetterClientId { get; init; }

    /// <summary>The consumer span's source and name (spec game-analytics 5.2: one trace from the change to its consumer).</summary>
    public required ActivitySource Source { get; init; }

    public required string SpanName { get; init; }

    /// <summary>Off: no fact is consumed (tests that drive the handler themselves, or read lag).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>The most messages one poll batch gathers (G8).</summary>
    public int MaxBatch { get; init; } = 500;

    /// <summary>How long a poll batch keeps gathering after its first message (G8).</summary>
    public TimeSpan BatchWait { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Attempts before a message that fails for a non-deterministic content reason is parked (G8).</summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>The backoff of a down failure starts here and doubles (G8).</summary>
    public TimeSpan DownBackoffStart { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The backoff of a down failure never exceeds this (G8).</summary>
    public TimeSpan DownBackoffMax { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Registration of a fact consumer (spec economy-split E14).</summary>
public static class FactConsumerServices
{
    /// <summary>
    /// Registers the consumer of <typeparamref name="THandler"/> (a singleton the service registers itself): its settings,
    /// <see cref="FactParking{THandler}"/>, <see cref="FactRedrive{THandler}"/> and the hosted <see cref="FactConsumerHost{THandler}"/>.
    /// </summary>
    public static IServiceCollection AddFactConsumer<THandler>(this IServiceCollection services,
        Func<IServiceProvider, FactConsumerSettings<THandler>> settings) where THandler : class, IFactHandler
    {
        services.AddSingleton(settings);
        services.AddSingleton<FactParking<THandler>>();
        services.AddSingleton<FactRedrive<THandler>>();
        services.AddSingleton<FactWatermark<THandler>>();
        services.AddSingleton<FactConsumerHost<THandler>>();
        services.AddHostedService(sp => sp.GetRequiredService<FactConsumerHost<THandler>>());
        return services;
    }
}

/// <summary>
/// Spec game-analytics G8 (shared since spec economy-split E14): one consumer of a group on a service's fact topics, from the
/// earliest offset. One thread owns the consumer and handles a batch between polls, so a rebalance (delivered inside a poll)
/// never interrupts a handler transaction.
/// <list type="bullet">
/// <item>A poll batch (up to <c>MaxBatch</c> messages, or what arrived within <c>BatchWait</c> of the first) is handled in
/// one transaction; then the offsets of every partition in it that is still assigned are committed (manual, as K6).</item>
/// <item>A batch failing for any reason but <b>down</b> is retried message by message, each in its own transaction: a poison
/// message parks (at once, or after <c>MaxAttempts</c>), the rest commit.</item>
/// <item><b>Down</b> (the database unreachable, G8's list): every assigned partition is paused, the unfinished messages are
/// held in memory and retried whole after a backoff (1 s doubling to 30 s); the loop keeps polling (heartbeats, rebalances),
/// and resumes every partition once the retry commits. Nothing is parked or skipped.</item>
/// <item>Revoked or lost partitions: their messages leave the batch being gathered or held, and no offset is committed for
/// them; the next owner reads from the last committed offset, and the handler's processed-event table drops what was handled
/// twice.</item>
/// <item>Spec topic-ids (with an <c>OffsetsTable</c> only, TI8): every message handed to the handler carries its topic's id. The ids
/// are looked up with one describe of the topics assigned since the last lookup (TI3), on this thread before the batch is
/// handled, and again for a topic whose offsets went backwards (TI5: the batch being gathered closes there, so no batch mixes two
/// lives of a partition). A describe that fails holds the batch exactly as a down database does (TI7), counted
/// <c>topic_id_unknown</c>.</item>
/// </list>
/// </summary>
public sealed class FactConsumerHost<THandler>(IOptions<KafkaOptions> kafkaOptions, FactConsumerSettings<THandler> settings,
    THandler handler, FactParking<THandler> parking, FactWatermark<THandler> watermark, TimeProvider clock,
    ILogger<FactConsumerHost<THandler>> logger)
    : BackgroundService where THandler : IFactHandler
{
    private readonly IFactConsumerMetrics _metrics = settings.Metrics;
    private readonly object _gate = new();
    private readonly HashSet<TopicPartition> _assigned = [];
    private readonly Dictionary<string, string> _nameOf = new(StringComparer.Ordinal);
    private List<FactMessage> _gathering = [];
    private List<FactMessage>? _held;   // down: the unfinished messages, retried whole
    private readonly Dictionary<string, string> _topicIds = new(StringComparer.Ordinal);   // TI3: full topic name → its id
    private readonly HashSet<string> _idNeeded = new(StringComparer.Ordinal);   // TI3, TI5: to look up before the next batch
    private readonly Dictionary<TopicPartition, long> _lastOffset = [];   // TI5: the last offset taken into a batch
    private readonly HashSet<TopicPartition> _fresh = [];   // TI5: assigned, no message taken yet (its first one triggers a lookup)
    private ConsumeResult<byte[]?, byte[]?>? _carry;   // TI5: the message whose offset went backwards, first of the next batch
    private IFactTopicIds? _ids;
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
        if (!settings.Enabled)
        {
            logger.LogInformation("The {Name} fact consumer is off", settings.Name);
            return Task.CompletedTask;
        }

        // A dedicated thread: Consume blocks, and the loop owns the consumer.
        return Task.Factory.StartNew(() => Run(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    private async Task Run(CancellationToken ct)
    {
        var kafka = kafkaOptions.Value;
        foreach (var name in settings.Topics)
        {
            _nameOf[kafka.Topic(name)] = name;
        }

        _backoff = settings.DownBackoffStart;
        var config = KafkaClients.Consumer(kafka, settings.ConsumerGroup, instanceId: null, clientId: settings.ClientId);
        using var consumer = new ConsumerBuilder<byte[]?, byte[]?>(config)
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka consumer: {Reason}", error.Reason))
            .SetPartitionsAssignedHandler((_, partitions) => OnAssigned(partitions))
            .SetPartitionsRevokedHandler((_, partitions) => OnRemoved(partitions.Select(p => p.TopicPartition), "revoked"))
            .SetPartitionsLostHandler((_, partitions) => OnRemoved(partitions.Select(p => p.TopicPartition), "lost"))
            .Build();
        _ids = settings.OffsetsTable is null ? null : (settings.TopicIds ?? (options => new KafkaFactTopicIds(options)))(kafka);
        consumer.Subscribe(settings.Topics.Select(kafka.Topic));
        logger.LogInformation("Consuming {Topics} as group {Group}", string.Join(", ", settings.Topics.Select(kafka.Topic)),
            kafka.Group(settings.ConsumerGroup));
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
                    // A topic not created yet (Runs creates them), a broker restart: librdkafka recovers by itself.
                    logger.LogDebug("Consume: {Reason}", ex.Error.Reason);
                    await Task.Delay(TimeSpan.FromMilliseconds(500), clock, ct);
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Stopping (a handler transaction cut short by the stop token rolls back; its messages are re-read by the next owner).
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

            _ids?.Dispose();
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
                if (await StampAsync(consumer, held, ct) is { } ready)   // the ids still unknown: it holds again (TI7)
                {
                    await ProcessAsync(consumer, ready, ct);   // down again: it holds again, with a longer backoff
                }

                if (_held is null)
                {
                    lock (_gate)
                    {
                        consumer.Resume(_assigned);
                    }

                    _paused = false;
                    _backoff = settings.DownBackoffStart;
                    logger.LogInformation("The {Name} consumer's held batch went through: resumed every partition", settings.Name);
                }
            }

            return;
        }

        var first = _carry ?? consumer.Consume(TimeSpan.FromMilliseconds(500));
        _carry = null;
        if (first?.Message is null)
        {
            return;   // nothing new (or an end-of-partition event)
        }

        lock (_gate)
        {
            if (!_assigned.Contains(first.TopicPartition))
            {
                return;   // a carried message whose partition was revoked since
            }

            NeedsLookup(consumer, first);   // TI5: the batch before it is handled already; its topic's id is looked up again
            _gathering = [Taken(consumer, first)];
        }

        var deadline = clock.GetUtcNow() + settings.BatchWait;
        while (_gathering.Count < settings.MaxBatch)
        {
            var left = deadline - clock.GetUtcNow();
            if (left <= TimeSpan.Zero)
            {
                break;
            }

            ConsumeResult<byte[]?, byte[]?>? next;
            try
            {
                next = consumer.Consume(left);
            }
            catch (ConsumeException ex) when (!ex.Error.IsFatal)
            {
                // Spec tiered-storage F2: another partition's fetch failed (its old facts are in S3, and the store is away). The batch
                // closes here and is handled: the client's position is past its messages, so dropped ones would never be read again.
                logger.LogDebug("Consume, with {Count} messages gathered: {Reason}", _gathering.Count, ex.Error.Reason);
                break;
            }

            if (next?.Message is null)
            {
                break;
            }

            lock (_gate)
            {
                if (_assigned.Contains(next.TopicPartition))
                {
                    if (ClosesTheBatch(next))
                    {
                        _carry = next;   // TI5: the batch closes here, with the ids it has; this message starts the next one
                        break;
                    }

                    NeedsLookup(consumer, next);
                    _gathering.Add(Taken(consumer, next));
                }
            }
        }

        List<FactMessage> batch;
        lock (_gate)
        {
            batch = _gathering;   // a revoke while gathering already removed its partitions' messages
            _gathering = [];
        }

        if (await StampAsync(consumer, batch, ct) is { } stamped)   // null: the ids are unknown and the batch is held (TI7)
        {
            await ProcessAsync(consumer, stamped, ct);
        }
    }

    /// <summary>
    /// Spec topic-ids TI3, TI7: the batch with every message's topic id, after one describe of the topics that need one (assigned
    /// since the last lookup, gone backwards, or never looked up). The describe fails: the batch is held as a down database holds
    /// (every partition paused, retried with the same backoff), <c>topic_id_unknown</c> counted once, and null returned. A host
    /// without a watermark (TI8) returns the batch as it is.
    /// </summary>
    private async Task<List<FactMessage>?> StampAsync(IConsumer<byte[]?, byte[]?> consumer, List<FactMessage> batch, CancellationToken ct)
    {
        if (_ids is null || batch.Count == 0)
        {
            return batch;
        }

        List<string> needed;
        lock (_gate)
        {
            // Only topics still assigned (one revoked or deleted since must not hold the others) or in the batch.
            var assigned = _assigned.Select(p => p.Topic).ToHashSet(StringComparer.Ordinal);
            needed = _idNeeded.Where(assigned.Contains).Concat(batch.Select(m => m.Topic).Where(t => !_topicIds.ContainsKey(t)))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        }

        if (needed.Count > 0)
        {
            try
            {
                var ids = await _ids.DescribeAsync(needed, DescribeTimeout, ct);
                if (needed.FirstOrDefault(t => !ids.ContainsKey(t)) is { } missing)
                {
                    throw new KafkaException(new Error(ErrorCode.UnknownTopicOrPart, $"no topic id for {missing}"));
                }

                lock (_gate)
                {
                    foreach (var topic in needed)
                    {
                        if (_topicIds.TryGetValue(topic, out var old) && old != ids[topic])
                        {
                            logger.LogWarning("The id of {Topic} changed from {OldId} to {NewId}: the topic was recreated", topic, old,
                                ids[topic]);
                        }

                        _topicIds[topic] = ids[topic];
                        _idNeeded.Remove(topic);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _metrics.Event(NameOf(needed[0]), "unknown", FactResults.TopicIdUnknown);
                Hold(consumer, batch, ex, $"cannot learn the id of {string.Join(", ", needed)}");
                return null;
            }
        }

        lock (_gate)
        {
            // A message keeps the id it was first stamped with (a held batch is stamped again on each retry): a later lookup
            // that found the topic recreated must not relabel messages read from its old life.
            return batch.Select(m => m.TopicId is null ? m with { TopicId = _topicIds[m.Topic] } : m).ToList();
        }
    }

    /// <summary>TI3: the describe's timeout (the admin request's own; the wait gives it a second more).</summary>
    private static readonly TimeSpan DescribeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// TI5: the message is at or below the last offset taken from its partition. Never after a fresh assignment (its partitions'
    /// last offsets are forgotten) nor after the host's own rewind while paused (a rewound message was never taken). Never without
    /// a watermark (TI8): there the batches stay as they were.
    /// </summary>
    private bool IsBackwards(ConsumeResult<byte[]?, byte[]?> result) =>
        _ids is not null && _lastOffset.TryGetValue(result.TopicPartition, out var last) && result.Offset.Value <= last;

    /// <summary>
    /// TI5 (review): the first message a partition gives since its assignment. Its position may have been reset on a topic
    /// recreated after the last lookup (a partition idle since its assignment has no last offset to go backwards from), so it
    /// triggers a lookup too.
    /// </summary>
    private bool IsFirst(ConsumeResult<byte[]?, byte[]?> result) => _ids is not null && _fresh.Contains(result.TopicPartition);

    /// <summary>
    /// TI5: the message is a lookup trigger and the batch being gathered already holds messages of its topic: it starts the next
    /// batch, so those keep the id they were read under and no batch mixes two lives of a partition. The first message of a
    /// partition whose topic still waits for its lookup since the assignment (TI3) closes nothing: the whole batch was read after it.
    /// </summary>
    private bool ClosesTheBatch(ConsumeResult<byte[]?, byte[]?> result) =>
        (IsBackwards(result) || (IsFirst(result) && !_idNeeded.Contains(result.Topic)))
        && _gathering.Exists(m => m.Topic == result.Topic);

    /// <summary>
    /// TI5: a message that went backwards, or a partition's first since its assignment, marks its topic for a lookup. Backwards,
    /// the group's offset is also committed back to the message at once (review): the batch before it committed its old-life
    /// position, which on the recreated topic would make the next owner (a rebalance, a crash, a long hold) skip the new topic's
    /// messages below it.
    /// </summary>
    private void NeedsLookup(IConsumer<byte[]?, byte[]?> consumer, ConsumeResult<byte[]?, byte[]?> result)
    {
        if (IsBackwards(result))
        {
            logger.LogWarning("The offsets of {Partition} went backwards (from {Last} to {Offset}): looking the topic's id up again",
                result.TopicPartition, _lastOffset[result.TopicPartition], result.Offset.Value);
            _idNeeded.Add(result.Topic);
            try
            {
                consumer.Commit([result.TopicPartitionOffset]);
            }
            catch (KafkaException ex)
            {
                _metrics.CommitFailure();
                logger.LogWarning("Committing {Partition} back to {Offset} failed ({Reason})", result.TopicPartition,
                    result.Offset.Value, ex.Error.Reason);
            }
        }
        else if (IsFirst(result))
        {
            _idNeeded.Add(result.Topic);
        }
    }

    /// <summary>
    /// The message taken into the batch being gathered: its partition's last offset moves to it (TI5). It is stamped with its
    /// topic's id now when that is known and no lookup is pending (review: a held batch must keep the id its messages were read
    /// under, not take the one a later lookup finds); otherwise <see cref="StampAsync"/> stamps it after the lookup.
    /// </summary>
    private FactMessage Taken(IConsumer<byte[]?, byte[]?> consumer, ConsumeResult<byte[]?, byte[]?> result)
    {
        _lastOffset[result.TopicPartition] = result.Offset.Value;
        _fresh.Remove(result.TopicPartition);
        var message = Received(consumer, result);
        return _ids is not null && !_idNeeded.Contains(result.Topic) && _topicIds.TryGetValue(result.Topic, out var id)
            ? message with { TopicId = id }
            : message;
    }

    /// <summary>Handles a batch (G8): whole first, then one by one; a down failure holds what is unfinished.</summary>
    private async Task ProcessAsync(IConsumer<byte[]?, byte[]?> consumer, List<FactMessage> batch, CancellationToken ct)
    {
        if (batch.Count == 0)
        {
            return;
        }

        _metrics.BatchSize(batch.Count);
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var span = StartSpan(batch);
            var results = await handler.HandleBatchAsync(batch, watermark, ct);
            _metrics.Process("batch", Stopwatch.GetElapsedTime(started));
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
                    var results = await handler.HandleBatchAsync([message], watermark, ct);
                    _metrics.Process("single", Stopwatch.GetElapsedTime(started));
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

                    if (kind == FailureClass.PoisonAfterAttempts && attempts < settings.MaxAttempts)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(100 * attempts), clock, ct);
                        continue;
                    }

                    try
                    {
                        await parking.ParkAsync(message, $"{ex.GetType().Name}: {ex.Message}", attempts, ct);
                        _metrics.Event(message.Name, message.Type ?? "unknown", FactResults.Parked);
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

    /// <summary>
    /// Counts what the committed batch did. A handler that returned the wrong number of results is a bug in it, logged as
    /// such; it never throws here, after the commit, which would make the host handle the batch again.
    /// </summary>
    private void Done(IReadOnlyList<FactMessage> batch, IReadOnlyList<string> results)
    {
        if (results.Count != batch.Count)
        {
            logger.LogError("The {Name} handler returned {Results} results for {Count} messages", settings.Name, results.Count,
                batch.Count);
        }

        var now = clock.GetUtcNow();
        for (var i = 0; i < batch.Count; i++)
        {
            var message = batch[i];
            var result = i < results.Count ? results[i] : "unknown";
            _metrics.Event(message.Name, message.Type ?? "unknown", result);
            if (result == FactResults.Processed && message.OccurredAt is { } occurred)
            {
                _metrics.EndToEnd(message.Name, now - occurred);
            }
        }
    }

    /// <summary>
    /// Down (G8), or a topic's id unknown (spec topic-ids TI7): pause every assigned partition, keep the unfinished messages, retry
    /// them after the backoff.
    /// </summary>
    private void Hold(IConsumer<byte[]?, byte[]?> consumer, List<FactMessage> unfinished, Exception cause, string? why = null)
    {
        lock (_gate)
        {
            _held = unfinished.Where(m => _assigned.Contains(m.TopicPartition)).ToList();
            consumer.Pause(_assigned);
        }

        _paused = true;
        _retryAt = clock.GetUtcNow() + _backoff;
        if (why is null)
        {
            logger.LogWarning("The {Name} database is down ({Message}): paused every partition, holding {Count} message(s), retry in {Backoff}",
                settings.Name, cause.Message, _held.Count, _backoff);
        }
        else
        {
            logger.LogWarning("The {Name} consumer {Why} ({Message}): paused every partition, holding {Count} message(s), retry in {Backoff}",
                settings.Name, why, cause.Message, _held.Count, _backoff);
        }

        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, settings.DownBackoffMax.Ticks));
    }

    /// <summary>
    /// Polls while paused, for heartbeats and rebalances. A message can still arrive from a partition assigned since the pause
    /// (or one librdkafka had fetched already): its partition is paused and rewound to it, so it is read again on resume.
    /// </summary>
    private void PollWhilePaused(IConsumer<byte[]?, byte[]?> consumer, DateTimeOffset until)
    {
        var wait = until - clock.GetUtcNow();
        ConsumeResult<byte[]?, byte[]?>? result = null;
        try
        {
            result = consumer.Consume(wait < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10)
                : wait > TimeSpan.FromMilliseconds(500) ? TimeSpan.FromMilliseconds(500) : wait);
        }
        catch (ConsumeException ex) when (!ex.Error.IsFatal)
        {
            // Spec tiered-storage F2: thrown on, it would end the batch being handled message by message and leave it unfinished.
            logger.LogDebug("Consume while paused: {Reason}", ex.Error.Reason);
        }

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
            // A carried message that went backwards (TI5) waits for the next step: its partition's old-life position is not
            // committed meanwhile (review), or a rebalance or crash before the step would start the next owner past the new
            // topic's messages below it. The next step commits the partition back to the carried message.
            var waiting = _carry?.TopicPartition;
            offsets = done.GroupBy(m => m.TopicPartition)
                .Where(g => _assigned.Contains(g.Key) && !g.Key.Equals(waiting))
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
            // A lost partition: its new owner handles those messages again, and the processed-event table drops them (G8).
            _metrics.CommitFailure();
            logger.LogWarning("The offset commit failed ({Reason}): the next owner re-reads those messages", ex.Error.Reason);
        }
    }

    private void OnAssigned(List<TopicPartition> partitions)
    {
        lock (_gate)
        {
            _assigned.UnionWith(partitions);
            foreach (var partition in partitions)
            {
                _lastOffset.Remove(partition);   // TI5: a fresh assignment starts wherever the group's offset is: not backwards
                if (_ids is not null)
                {
                    _idNeeded.Add(partition.Topic);   // TI3: looked up before the next batch, never here inside the rebalance
                    _fresh.Add(partition);
                }
            }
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
            foreach (var partition in removed)
            {
                _lastOffset.Remove(partition);
                _fresh.Remove(partition);
            }

            // A topic none of whose partitions is assigned any more needs no lookup (deleted, it would hold the others for good).
            _idNeeded.RemoveWhere(topic => !_assigned.Any(p => p.Topic == topic));

            if (_carry is { } carried && removed.Contains(carried.TopicPartition))
            {
                _carry = null;
            }
        }

        logger.LogInformation("Partitions {How}: {Partitions}", how, string.Join(", ", removed));
    }

    private string NameOf(string topic) => _nameOf.GetValueOrDefault(topic, topic);

    /// <summary>
    /// The message, with its partition's end for the watermark's gap check (F12): as librdkafka last saw it (local, no request),
    /// else asked of the broker (spec data-retention, review: one request, only while librdkafka has none). Still unknown: null,
    /// and the watermark then processes the message instead of skipping it (the receipts still catch a duplicate).
    /// </summary>
    private FactMessage Received(IConsumer<byte[]?, byte[]?> consumer, ConsumeResult<byte[]?, byte[]?> result)
    {
        var high = consumer.GetWatermarkOffsets(result.TopicPartition).High;
        if (high == Offset.Unset)
        {
            try
            {
                high = consumer.QueryWatermarkOffsets(result.TopicPartition, WatermarkQueryTimeout).High;
            }
            catch (KafkaException ex)
            {
                logger.LogWarning(ex, "Could not read the end of {Topic} [{Partition}] for the watermark's gap check", result.Topic,
                    result.Partition.Value);
                high = Offset.Unset;
            }
        }

        return FactMessage.From(result, NameOf(result.Topic)) with { HighWatermark = high == Offset.Unset ? null : high.Value };
    }

    /// <summary>Short: the query blocks the consume loop; a slow broker is "unknown" (the message is processed), never a stall.</summary>
    private static readonly TimeSpan WatermarkQueryTimeout = TimeSpan.FromSeconds(1);

    private Activity? StartSpan(IReadOnlyList<FactMessage> batch) => FactSpans.StartBatchSpan(settings.Source, settings.SpanName, batch);
}

/// <summary>The consumer span of a batch of facts (every <see cref="FactConsumerHost{THandler}"/>).</summary>
public static class FactSpans
{
    /// <summary>
    /// The consumer span (analytics: <c>analytics.project</c>), a child of the change's trace when the first message carries
    /// a <c>traceparent</c> (spec game-analytics 5.2: upload, relay, consumer in one trace), and <b>linked</b> to the trace of
    /// every other message of the batch (spec observability O5b: a fact batched with others stays findable from its own
    /// upload). One link per other trace; a missing or malformed header adds no link (F3).
    /// </summary>
    public static Activity? StartBatchSpan(ActivitySource source, string name, IReadOnlyList<FactMessage> batch)
    {
        ActivityContext.TryParse(batch[0].Header(FactTopics.TraceParentHeader), null, out var parent);
        List<ActivityLink>? links = null;
        HashSet<ActivityTraceId>? linked = null;
        for (var i = 1; i < batch.Count; i++)
        {
            // One link per other trace: facts of one upload often share a batch (and the parent's own trace needs none).
            if (ActivityContext.TryParse(batch[i].Header(FactTopics.TraceParentHeader), null, out var other)
                && other.TraceId != parent.TraceId && (linked ??= []).Add(other.TraceId))
            {
                (links ??= []).Add(new ActivityLink(other));
            }
        }

        var span = source.StartActivity(name, ActivityKind.Consumer, parent, links: links);
        span?.SetTag("messaging.system", "kafka");
        span?.SetTag("messaging.batch.message_count", batch.Count);
        if (batch.Select(m => m.Name).Distinct(StringComparer.Ordinal).ToList() is [var topic])
        {
            span?.SetTag("messaging.destination.name", topic);
        }

        return span;
    }
}

/// <summary>Spec topic-ids TI3: where a fact consumer learns its topics' ids.</summary>
public interface IFactTopicIds : IDisposable
{
    /// <summary>
    /// The id of each of <paramref name="topics"/> (full names), in Kafka's base64 form (TI2). Throws when the broker does not answer
    /// within <paramref name="timeout"/>, or a topic is in error; a topic missing from the answer counts as unknown too.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> DescribeAsync(IReadOnlyList<string> topics, TimeSpan timeout, CancellationToken ct);
}

/// <summary>Spec topic-ids TI3: the ids from Kafka's admin API, one <c>DescribeTopics</c> request per call; one admin client per host.</summary>
public sealed class KafkaFactTopicIds(KafkaOptions options) : IFactTopicIds
{
    private readonly IAdminClient _admin = new AdminClientBuilder(KafkaClients.Admin(options)).Build();

    public async Task<IReadOnlyDictionary<string, string>> DescribeAsync(IReadOnlyList<string> topics, TimeSpan timeout,
        CancellationToken ct)
    {
        var result = await _admin.DescribeTopicsAsync(TopicCollection.OfTopicNames(topics), new DescribeTopicsOptions { RequestTimeout = timeout })
            .WaitAsync(timeout + TimeSpan.FromSeconds(1), ct);
        return result.TopicDescriptions
            .Where(d => d.Error.Code == ErrorCode.NoError && d.TopicId is { } id && (id.MostSignificantBits != 0 || id.LeastSignificantBits != 0))
            .ToDictionary(d => d.Name, d => Format(d.TopicId), StringComparer.Ordinal);
    }

    /// <summary>
    /// TI2: Kafka's own form, as <c>kafka-topics.sh --describe</c> prints it: URL-safe base64 of the 16 bytes (most significant half
    /// first, big-endian), unpadded. Not <c>Uuid.ToString()</c>: Confluent.Kafka 2.16.0 writes standard base64 (<c>/</c> and <c>+</c>
    /// where Kafka writes <c>_</c> and <c>-</c>), measured by the TI2 test.
    /// </summary>
    public static string Format(Uuid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes, id.MostSignificantBits);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes[8..], id.LeastSignificantBits);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public void Dispose() => _admin.Dispose();
}
