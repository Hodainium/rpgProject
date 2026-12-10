using System.Collections.Concurrent;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Facts;
using Rpg.Hosting.Outbox;
using Rpg.Verification;

namespace Rpg.Challenges;

/// <summary>
/// What Challenges' outbox publishes (spec challenges J12, J14): its fact topic <c>challenge.facts</c> (rows of fact envelopes, one
/// message each, keyed by the player), and no jobs. The relay, store and sink are the shared ones; this file follows Economy's
/// <c>EconomyOutbox.cs</c> (spec economy-split PR 5), the template for a service's own outbox.
/// </summary>
public static class ChallengeOutbox
{
    public static KafkaOutboxRouting Routing { get; } = new()
    {
        FactTopics = new HashSet<string>(StringComparer.Ordinal) { ChallengeFactTopics.ChallengeFacts },
    };

    /// <summary>
    /// The topics Challenges owns and creates (3.6): <c>challenge.facts</c> (12 partitions as the other fact topics, kept forever) and
    /// its consumer's dead-letter topic <c>challenges.dlq</c> (30 days).
    /// </summary>
    public static IReadOnlyList<JobTopic> Topics(KafkaOptions options) =>
    [
        new(ChallengeFactTopics.ChallengeFacts, options.FactPartitions, JobTopic.Forever),
        new(ChallengeConsumers.DeadLetter, options.FactDeadLetterPartitions, TimeSpan.FromDays(30)),
    ];
}

/// <summary>
/// Challenges' producer side of Kafka (as Economy's, spec economy-split E15): the idempotent producer the outbox relay publishes with, and a
/// background loop that creates <c>challenge.facts</c> and <c>challenges.dlq</c> when they are missing and keeps a metadata check fresh, so a fact row parks only
/// for a topic that is really gone (game-analytics F14: missing over several checks of a reachable broker). librdkafka connects in
/// the background: startup never blocks, and Kafka down only makes the facts wait in <c>challenge_outbox</c> (F8). The consumer has a
/// client of its own (the shared host). Disposal follows Runs' <c>KafkaConnection</c>: never while
/// the loop is inside a blocking call on a handle, never twice.
/// </summary>
public sealed class ChallengeKafka(IOptions<KafkaOptions> options, ILogger<ChallengeKafka> logger) : BackgroundService, IOutboxKafka
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);

    private readonly Lazy<IProducer<string, byte[]>> _producer = new(() =>
        new ProducerBuilder<string, byte[]>(KafkaClients.Producer(options.Value, "rpg-challenges"))
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka producer: {Reason}", error.Reason))
            .Build());

    private readonly Lazy<IAdminClient> _admin = new(() =>
        new AdminClientBuilder(KafkaClients.Admin(options.Value))
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka admin: {Reason}", error.Reason))
            .Build());

    private readonly ConcurrentDictionary<string, DateTime> _missingSince = new(StringComparer.Ordinal);
    private volatile bool _ensured;
    private string _lastError = "";
    private int _stopped;

    public KafkaOptions Options => options.Value;

    public IProducer<string, byte[]> Producer => _producer.Value;

    /// <summary><c>challenge.facts</c> was created or found once.</summary>
    public bool TopicsReady => _ensured;

    public bool MissingFor(string topic, TimeSpan span) =>
        _missingSince.TryGetValue(topic, out var since) && DateTime.UtcNow - since >= span;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var topics = ChallengeOutbox.Topics(options.Value);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_ensured)
                {
                    // Blocking calls: off the startup thread.
                    await Task.Run(() => VerifyKafka.EnsureTopicListAsync(_admin.Value, options.Value, topics, logger, stoppingToken),
                        stoppingToken);
                    _ensured = true;
                    logger.LogInformation("Kafka at {Servers}: {Topic} is ready", options.Value.BootstrapServers,
                        options.Value.Topic(ChallengeFactTopics.ChallengeFacts));
                }

                // A topic deleted after startup is never recreated here (spec kafka-jobs F15): its rows park in the outbox after
                // the sink's grace and an operator recreates it.
                var counts = await Task.Run(() => VerifyKafka.PartitionCounts(_admin.Value, options.Value, topics), stoppingToken);
                foreach (var topic in topics)
                {
                    if (counts.ContainsKey(topic.Name))
                    {
                        _missingSince.TryRemove(topic.Name, out _);
                    }
                    else if (_missingSince.TryAdd(topic.Name, DateTime.UtcNow))
                    {
                        logger.LogError("Kafka topic {Topic} is missing: challenge facts wait, then park in challenge_outbox",
                            options.Value.Topic(topic.Name));
                    }
                }

                _lastError = "";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Only checks that reached the broker say a topic is missing: an unreachable broker parks nothing (F14).
                _missingSince.Clear();
                if (ex.Message != _lastError)
                {
                    _lastError = ex.Message;
                    logger.LogWarning("Kafka not reachable or {Topic} not created ({Message}); retrying every {Interval}",
                        options.Value.Topic(ChallengeFactTopics.ChallengeFacts), ex.Message, CheckInterval);
                }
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

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await DisposeClientsAsync();
    }

    /// <summary>Also when the host never stopped: a librdkafka handle left to the finalizer can crash the process.</summary>
    public override void Dispose()
    {
        base.Dispose();
        DisposeClientsAsync().GetAwaiter().GetResult();
    }

    private async Task DisposeClientsAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;   // a second Dispose of a librdkafka handle is a native double free
        }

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
    }

    /// <summary>Connections whose clients could not be disposed safely: kept reachable so no finalizer ever runs on them.</summary>
    private static readonly ConcurrentBag<ChallengeKafka> Leaked = [];
}
