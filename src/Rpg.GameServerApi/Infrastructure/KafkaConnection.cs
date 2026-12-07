using Confluent.Kafka;
using Microsoft.Extensions.Options;
using Rpg.Verification;

namespace Rpg.GameServerApi.Infrastructure;

/// <summary>
/// The API's Kafka clients (spec kafka-jobs 2, "Startup"): one idempotent producer for the outbox relay and one admin client
/// for topic creation and the monitor. librdkafka connects in the background, so startup never blocks. The background loop
/// ensures the job topics (create if missing, the role RabbitMQ's declares had) and then keeps a metadata check fresh for
/// readiness: Kafka unreachable for longer than <see cref="StaleAfter"/> reads Unhealthy.
/// </summary>
public sealed class KafkaConnection(IOptions<KafkaOptions> options, ILogger<KafkaConnection> logger,
    KafkaProducerHook? producerHook = null) : BackgroundService, IOutboxKafka
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);
    // Longer than a check interval plus GetMetadata's own 5 s limit, so a slow answer from a working broker never flaps readiness.
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);

    private readonly Lazy<IProducer<string, byte[]>> _producer = new(() =>
    {
        var producer = new ProducerBuilder<string, byte[]>(KafkaClients.Producer(options.Value, "rpg-game-server-api"))
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka producer: {Reason}", error.Reason))
            .Build();
        return producerHook?.Wrap(producer) ?? producer;   // tests only (game-analytics F12)
    });

    private readonly Lazy<IAdminClient> _admin = new(() =>
        new AdminClientBuilder(KafkaClients.Admin(options.Value))
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka admin: {Reason}", error.Reason))
            .Build());

    // Committed offsets are read with an unsubscribed consumer per group (it never joins the group), not with the admin
    // client: AdminClient.ListConsumerGroupOffsetsAsync against an unreachable broker crashes the process natively
    // (access violation; reproduced on Windows with Confluent.Kafka 2.15.1 and 2.16.0, spec kafka-jobs 5.1).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<IConsumer<Ignore, Ignore>>> _readers = new();

    private long _lastSeenTicks;
    private int _stopped;
    private volatile bool _ensured;
    private volatile bool _factsEnsured;
    private int _factsEnsuring;
    private string _factsError = "";
    // Spec game-analytics F14: when each watched topic was first seen missing, so a fact row parks only for a topic that is
    // really gone, not for one metadata answer with an error (a leader election).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _missingSince = new(StringComparer.Ordinal);
    private string _missingLogged = "";

    public KafkaOptions Options => options.Value;

    public IProducer<string, byte[]> Producer => _producer.Value;

    public IAdminClient Admin => _admin.Value;

    /// <summary>
    /// The partitions among <paramref name="ranges"/> where a <c>read_committed</c> reader starting at <c>From</c> finds no record
    /// before <c>End</c>: what lies between is only transaction markers or aborted records (spec economy-split E6: each
    /// transaction's commit marker takes an offset, so a finished partition's end is one past the group's committed offset).
    /// A partition not settled within <paramref name="timeout"/> counts as not drained. Blocking; never joins a group.
    /// </summary>
    public HashSet<TopicPartition> Drained(IReadOnlyCollection<(TopicPartition Partition, long From, long End)> ranges, TimeSpan timeout)
    {
        var drained = new HashSet<TopicPartition>();
        if (ranges.Count == 0)
        {
            return drained;
        }

        if (Volatile.Read(ref _stopped) == 1)
        {
            throw new ObjectDisposedException(nameof(KafkaConnection));
        }

        using var reader = new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig
            {
                BootstrapServers = options.Value.BootstrapServers, GroupId = "rpg-game-server-api-peek", EnableAutoCommit = false,
                IsolationLevel = IsolationLevel.ReadCommitted, EnablePartitionEof = true, ClientId = "rpg-game-server-api-peek",
            })
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka peek reader: {Reason}", error.Reason))
            .Build();
        var open = ranges.ToDictionary(r => r.Partition, r => r.End);
        reader.Assign(ranges.Select(r => new TopicPartitionOffset(r.Partition, r.From)));
        var deadline = DateTime.UtcNow + timeout;
        while (open.Count > 0 && DateTime.UtcNow < deadline)
        {
            var result = reader.Consume(TimeSpan.FromMilliseconds(100));
            if (result is null || !open.TryGetValue(result.TopicPartition, out var end))
            {
                continue;
            }

            if (result.IsPartitionEOF && result.Offset.Value >= end)
            {
                drained.Add(result.TopicPartition);
            }

            if (result.IsPartitionEOF && result.Offset.Value < end)
            {
                continue;   // the end moved on while we read: wait for the record or the new end
            }

            open.Remove(result.TopicPartition);   // a record (not drained), or the end reached (drained)
        }

        reader.Unassign();
        return drained;
    }

    /// <summary>
    /// The committed offset of each partition for <paramref name="group"/> (prefixed), blocking up to
    /// <paramref name="timeout"/>. A consumer is not thread-safe: one call at a time per group.
    /// </summary>
    public List<TopicPartitionOffset> Committed(string group, IEnumerable<TopicPartition> partitions, TimeSpan timeout)
    {
        if (Volatile.Read(ref _stopped) == 1)
        {
            throw new ObjectDisposedException(nameof(KafkaConnection));
        }

        var reader = _readers.GetOrAdd(group, g => new Lazy<IConsumer<Ignore, Ignore>>(() =>
            new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig
                {
                    BootstrapServers = options.Value.BootstrapServers, GroupId = g, EnableAutoCommit = false,
                    ClientId = "rpg-game-server-api-offsets",
                })
                .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
                .SetErrorHandler((_, error) => logger.LogDebug("Kafka offsets reader: {Reason}", error.Reason))
                .Build())).Value;
        lock (reader)
        {
            return reader.Committed(partitions, timeout);
        }
    }

    /// <summary>
    /// The job topics were ensured at startup and the broker answered a metadata request recently. A topic deleted later
    /// does not change this: uploads still commit (Postgres decides), so the API stays in rotation; the missing topic shows in
    /// <see cref="Missing"/>, the <c>rpg_kafka_partitions</c> gauge (0) and the <c>VerifyTopicMissing</c> alert.
    /// </summary>
    public bool IsHealthy =>
        _ensured && DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastSeenTicks) < StaleAfter.Ticks;

    /// <summary>The fact topics were ensured once (game-analytics G3). Not part of <see cref="IsHealthy"/>: nothing waits on it.</summary>
    public bool FactTopicsReady => _factsEnsured;

    /// <summary>The actual partition count of each job and fact topic that exists, by unprefixed name (empty until ensured).</summary>
    public IReadOnlyDictionary<string, int> Partitions { get; private set; } = new Dictionary<string, int>();

    /// <summary>
    /// Job and fact topics that are not there now: deleted by hand after startup (never recreated here, spec kafka-jobs F15), or
    /// fact topics the broker refused to create (spec game-analytics G3).
    /// </summary>
    public IReadOnlyList<string> Missing { get; private set; } = [];

    /// <summary>Whether <paramref name="topic"/> has been missing for at least <paramref name="span"/> (game-analytics F14).</summary>
    public bool MissingFor(string topic, TimeSpan span) =>
        _missingSince.TryGetValue(topic, out var since) && DateTime.UtcNow - since >= span;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_ensured)
                {
                    // Startup only creates missing topics (spec kafka-jobs 2, "Startup"). Blocking calls: off the startup thread.
                    await Task.Run(() => VerifyKafka.EnsureTopicsAsync(Admin, options.Value, logger, stoppingToken), stoppingToken);
                    _ensured = true;
                    logger.LogInformation("Kafka at {Servers}: the job topics are ready", options.Value.BootstrapServers);
                }

                if (!_factsEnsured && Interlocked.CompareExchange(ref _factsEnsuring, 1, 0) == 0)
                {
                    // Spec game-analytics G3: the fact topics, after the job topics and off this loop, so a slow or refusing
                    // broker never delays the health check (readiness and verification do not wait on them). Tried again on a
                    // later check until it works once; an error is logged when it changes.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await VerifyKafka.EnsureFactTopicsAsync(Admin, options.Value, logger, stoppingToken);
                            _factsEnsured = true;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            if (ex.Message != _factsError)
                            {
                                _factsError = ex.Message;
                                logger.LogError("The fact topics could not be created ({Message}); fact rows for them park in the outbox",
                                    ex.Message);
                            }
                        }
                        finally
                        {
                            Volatile.Write(ref _factsEnsuring, 0);
                        }
                    }, stoppingToken);
                }

                // F15 (user, 2026-11-29): a topic deleted after startup is never recreated here. A job's produce fails and the
                // relay retries it as transient; a fact row parks (game-analytics F14); an operator recreates the topic,
                // alerted by VerifyTopicMissing.
                var watched = VerifyKafka.AllTopics(options.Value);
                Partitions = await Task.Run(() => VerifyKafka.PartitionCounts(Admin, options.Value, watched), stoppingToken);
                Missing = [.. watched.Select(t => t.Name).Where(name => !Partitions.ContainsKey(name))];
                foreach (var name in Missing)
                {
                    _missingSince.TryAdd(name, DateTime.UtcNow);
                }

                foreach (var name in _missingSince.Keys.Where(name => !Missing.Contains(name)))
                {
                    _missingSince.TryRemove(name, out _);
                }

                var missing = string.Join(", ", Missing.Select(options.Value.Topic));
                if (missing != _missingLogged)
                {
                    if (missing.Length > 0)
                    {
                        logger.LogError(
                            "Kafka topics missing: {Topics}. Step jobs for them wait in the outbox; fact rows for them park and are " +
                            "redriven once the topic is recreated (POST /api/v1/admin/outbox/redrive)", missing);
                    }
                    else if (_missingLogged.Length > 0)
                    {
                        logger.LogInformation("Kafka topics back: {Topics}", _missingLogged);
                    }

                    _missingLogged = missing;
                }

                Interlocked.Exchange(ref _lastSeenTicks, DateTime.UtcNow.Ticks);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Game-analytics F14: "missing" counts only over checks that reached the broker; an unreachable broker says
                // nothing about a topic, so fact rows never park on a restart.
                _missingSince.Clear();
                logger.LogWarning("Kafka not reachable ({Message}); retrying in {Interval}", ex.Message, CheckInterval);
            }

            try
            {
                await Task.Delay(CheckInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Safe to call more than once (a test may stop the host and then dispose it): the clients are disposed once.</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await DisposeClientsAsync();
    }

    /// <summary>
    /// Also when the host never ran <see cref="StopAsync"/> (a start that failed, a factory disposed early): a librdkafka
    /// handle left to the finalizer is destroyed on the GC thread while librdkafka's own threads may still call the log and
    /// error delegates, which are collected by then: a native access violation that kills the process.
    /// </summary>
    public override void Dispose()
    {
        base.Dispose();   // cancels the loop
        DisposeClientsAsync().GetAwaiter().GetResult();
    }

    private async Task DisposeClientsAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;   // a second Dispose of a librdkafka handle is a native double free
        }

        // A handle disposed while another thread is inside a blocking call on it (GetMetadata waits up to 5 s for an
        // unreachable broker) is a native use-after-free. Wait for the loop to leave it; if it never does, keep the clients
        // alive (rooted) rather than crash the process.
        if (ExecuteTask is { IsCompleted: false } running)
        {
            try
            {
                await running.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                logger.LogWarning("Kafka check still running at shutdown: the clients are not disposed");
                Leaked.Add(this);
                return;
            }
        }

        if (_producer.IsValueCreated)
        {
            _producer.Value.Flush(TimeSpan.FromSeconds(5));
            _producer.Value.Dispose();
        }

        if (_admin.IsValueCreated)
        {
            _admin.Value.Dispose();
        }

        foreach (var reader in _readers.Values.Where(r => r.IsValueCreated).Select(r => r.Value))
        {
            lock (reader)
            {
                reader.Dispose();   // never subscribed: nothing to close
            }
        }
    }

    /// <summary>Connections whose clients could not be disposed safely: kept reachable so no finalizer ever runs on them.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentBag<KafkaConnection> Leaked = [];
}
