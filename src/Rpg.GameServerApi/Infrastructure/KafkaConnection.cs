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
public sealed class KafkaConnection(IOptions<KafkaOptions> options, ILogger<KafkaConnection> logger) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);
    // Longer than a check interval plus GetMetadata's own 5 s limit, so a slow answer from a working broker never flaps readiness.
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);

    private readonly Lazy<IProducer<string, byte[]>> _producer = new(() =>
        new ProducerBuilder<string, byte[]>(VerifyKafka.Producer(options.Value, "rpg-game-server-api"))
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka producer: {Reason}", error.Reason))
            .Build());

    private readonly Lazy<IAdminClient> _admin = new(() =>
        new AdminClientBuilder(VerifyKafka.Admin(options.Value))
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
    private string _missingLogged = "";

    public KafkaOptions Options => options.Value;

    public IProducer<string, byte[]> Producer => _producer.Value;

    public IAdminClient Admin => _admin.Value;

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

    /// <summary>The actual partition count of each job topic that exists, by unprefixed name (empty until ensured).</summary>
    public IReadOnlyDictionary<string, int> Partitions { get; private set; } = new Dictionary<string, int>();

    /// <summary>Job topics that existed at startup and are gone now (deleted by hand): never recreated here (spec kafka-jobs F15).</summary>
    public IReadOnlyList<string> Missing { get; private set; } = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_ensured)
                {
                    // Startup only creates missing topics (spec kafka-jobs 2, "Startup"). Blocking calls: off the startup thread.
                    Partitions = await Task.Run(() => VerifyKafka.EnsureTopicsAsync(Admin, options.Value, logger, stoppingToken),
                        stoppingToken);
                    _ensured = true;
                    logger.LogInformation("Kafka at {Servers}: the job topics are ready", options.Value.BootstrapServers);
                }
                else
                {
                    // F15 (user, 2026-11-29): a topic deleted after startup is never recreated here. Its produces fail and the
                    // relay retries them as transient; an operator recreates the topic, alerted by VerifyTopicMissing.
                    Partitions = await Task.Run(() => VerifyKafka.PartitionCounts(Admin, options.Value), stoppingToken);
                }

                Missing = [.. VerifyKafka.Topics(options.Value).Select(t => t.Name).Where(name => !Partitions.ContainsKey(name))];
                var missing = string.Join(", ", Missing.Select(options.Value.Topic));
                if (missing != _missingLogged)
                {
                    if (missing.Length > 0)
                    {
                        logger.LogError("Kafka job topics missing: {Topics}. Jobs for them wait in the outbox; recreate the topics",
                            missing);
                    }
                    else if (_missingLogged.Length > 0)
                    {
                        logger.LogInformation("Kafka job topics back: {Topics}", _missingLogged);
                    }

                    _missingLogged = missing;
                }

                Interlocked.Exchange(ref _lastSeenTicks, DateTime.UtcNow.Ticks);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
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
