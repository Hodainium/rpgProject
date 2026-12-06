using Confluent.Kafka;
using Microsoft.Extensions.Options;
using Rpg.Verification;

namespace Rpg.VerifierWorker;

/// <summary>
/// The worker's shared Kafka clients (spec kafka-jobs 3): one idempotent producer for retries and dead letters (used by
/// the slots and the retry consumer; the producer is thread-safe) and the admin client that ensures the job topics at
/// startup. The consumers are not here: each poll loop owns its own (K3).
/// </summary>
public sealed class WorkerKafka(IOptions<KafkaOptions> options, ILogger<WorkerKafka> logger) : IDisposable
{
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(2);

    private readonly Lazy<IProducer<string, byte[]>> _producer = new(() =>
        new ProducerBuilder<string, byte[]>(KafkaClients.Producer(options.Value, "rpg-verifier-worker"))
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka producer: {Reason}", error.Reason))
            .Build());

    private readonly SemaphoreSlim _ensureGate = new(1, 1);
    private bool _ensured;

    public KafkaOptions Options => options.Value;

    public IProducer<string, byte[]> Producer => _producer.Value;

    public string Topic(string name) => options.Value.Topic(name);

    /// <summary>Creates the job topics if missing (idempotent, like the API), retrying until Kafka answers.</summary>
    public async Task EnsureTopicsAsync(CancellationToken ct)
    {
        await _ensureGate.WaitAsync(ct);
        try
        {
            while (!_ensured)
            {
                try
                {
                    using var admin = new AdminClientBuilder(KafkaClients.Admin(options.Value))
                        .SetLogHandler((_, _) => { })
                        .Build();
                    await Task.Run(() => VerifyKafka.EnsureTopicsAsync(admin, options.Value, logger, ct), ct);
                    _ensured = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("Kafka unreachable ({Message}); retrying in {Interval}", ex.Message, Retry);
                    await Task.Delay(Retry, ct);
                }
            }
        }
        finally
        {
            _ensureGate.Release();
        }
    }

    /// <summary>A message for a job topic: the key and value kept, the headers given.</summary>
    public static Message<string, byte[]> Message(string key, byte[] value, Headers headers) =>
        new() { Key = key, Value = value, Headers = headers };

    public void Dispose()
    {
        if (_producer.IsValueCreated)
        {
            _producer.Value.Flush(TimeSpan.FromSeconds(5));
            _producer.Value.Dispose();
        }
    }
}
