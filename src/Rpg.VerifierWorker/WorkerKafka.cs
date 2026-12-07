using System.Diagnostics;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using Rpg.Verification;

namespace Rpg.VerifierWorker;

/// <summary>What became of one worker transaction (the <c>rpg_worker_transactions_total</c> label).</summary>
public enum TransactionOutcome
{
    Committed, Aborted, Fenced, Abandoned,

    /// <summary>Aborted for a reason a retry cannot fix (a message larger than Kafka takes): the caller must send something else.</summary>
    Refused,
}

/// <summary>One message of a transaction: the topic (unprefixed) and the message.</summary>
public sealed record OutgoingMessage(string Topic, Message<string, byte[]> Message);

/// <summary>
/// The worker's Kafka clients (spec kafka-jobs 3; transactional since spec economy-split E6). <b>One transactional producer per
/// worker process</b>, <c>transactional.id</c> = <c>verifier-{workerId}</c>: every job a slot finishes, and every message the
/// retry relay moves, is one transaction that produces its outputs (the verdict, a retry, a dead letter) and commits its input
/// offset with the consumer's group metadata. A crash before the commit leaves nothing a <c>read_committed</c> reader sees,
/// and the job is read again; a restart with the same id fences the old producer; offsets sent with the metadata of an older
/// group generation (a zombie after a rebalance) are refused by the coordinator. Transactions on one producer are serial:
/// the step loop and the retry loop take turns (milliseconds each; the replay itself is outside). The admin client ensures
/// the topics at startup. The consumers are not here: each poll loop owns its own (K3).
/// </summary>
public sealed class WorkerKafka(IOptions<KafkaOptions> options, IOptions<VerifierOptions> verifier, WorkerMetrics metrics,
    ILogger<WorkerKafka> logger) : IDisposable
{
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TransactionWait = TimeSpan.FromSeconds(15);

    private readonly object _transactionGate = new();
    private IProducer<string, byte[]>? _producer;
    private readonly SemaphoreSlim _ensureGate = new(1, 1);
    private bool _ensured;

    public KafkaOptions Options => options.Value;

    public string Topic(string name) => options.Value.Topic(name);

    /// <summary>The unprefixed transactional id (the prefix is put before it, as before every group).</summary>
    public string TransactionalId => "verifier-" + verifier.Value.EffectiveInstanceId;

    /// <summary>Tests (F1): runs inside the transaction after the produces, before the commit. True = the process "dies" here: no
    /// commit, no abort, the transaction left open (the next producer with this id aborts it).</summary>
    internal Func<bool>? AbandonBeforeCommit { get; set; }

    /// <summary>Tests (F4): runs right before the commit; throwing makes the transaction abort.</summary>
    internal Action<IReadOnlyList<TopicPartitionOffset>>? BeforeCommit { get; set; }

    /// <summary>
    /// One transaction: <paramref name="messages"/>, then <paramref name="offsets"/> with <paramref name="group"/>, then the
    /// commit. Never throws for Kafka's trouble: a failure aborts (or, fenced, drops the producer for a new one) and the caller
    /// reads the input again.
    /// </summary>
    public TransactionOutcome Commit(IReadOnlyList<OutgoingMessage> messages, IReadOnlyList<TopicPartitionOffset> offsets,
        IConsumerGroupMetadata group)
    {
        lock (_transactionGate)
        {
            var started = Stopwatch.GetTimestamp();
            var outcome = CommitLocked(messages, offsets, group);
            metrics.WorkerTransaction(outcome, Stopwatch.GetElapsedTime(started));
            return outcome;
        }
    }

    private TransactionOutcome CommitLocked(IReadOnlyList<OutgoingMessage> messages, IReadOnlyList<TopicPartitionOffset> offsets,
        IConsumerGroupMetadata group)
    {
        IProducer<string, byte[]> producer;
        try
        {
            producer = _producer ??= Create();
        }
        catch (KafkaException ex)
        {
            logger.LogWarning("The transactional producer is not ready ({Reason}); the input will be read again", ex.Error.Reason);
            return TransactionOutcome.Aborted;
        }

        var begun = false;
        try
        {
            producer.BeginTransaction();
            begun = true;
            foreach (var outgoing in messages)
            {
                producer.Produce(Topic(outgoing.Topic), outgoing.Message);   // the commit flushes and fails if one was not delivered
            }

            producer.SendOffsetsToTransaction(offsets, group, TransactionWait);
            if (AbandonBeforeCommit?.Invoke() == true)
            {
                producer.Flush(TransactionWait);
                _producer = null;   // the "dead" process's producer: never used or disposed again
                return TransactionOutcome.Abandoned;
            }

            BeforeCommit?.Invoke(offsets);
            producer.CommitTransaction(TransactionWait);
            return TransactionOutcome.Committed;
        }
        catch (KafkaException ex) when (ProducerFenced(ex))
        {
            // Another producer took this id over (a restart of this worker): this producer is dead. A new one for the next
            // transaction; the job is read again.
            logger.LogWarning("The producer was fenced ({Code}: {Reason}); a new one is made", ex.Error.Code, ex.Error.Reason);
            Drop(producer);
            return TransactionOutcome.Fenced;
        }
        catch (KafkaException ex) when (GenerationFenced(ex))
        {
            // F1b: the group moved on (a rebalance) since this job was read; the coordinator refuses its offsets. The new owner
            // runs the job; this transaction is aborted and the producer stays usable.
            logger.LogInformation("The transaction's offsets belong to an older group generation ({Code}); aborted", ex.Error.Code);
            if (!TryAbort(producer))
            {
                Drop(producer);
            }

            return TransactionOutcome.Fenced;
        }
        catch (KafkaException ex) when (ex.Error.Code is ErrorCode.MsgSizeTooLarge)
        {
            logger.LogWarning("Kafka refused a message of the transaction as too large; aborting");
            if (begun && !TryAbort(producer))
            {
                Drop(producer);
            }

            return TransactionOutcome.Refused;
        }
        catch (Exception ex) when (ex is KafkaException or InvalidOperationException)
        {
            logger.LogWarning("The transaction failed ({Message}); aborting, the input will be read again", ex.Message);
            if (begun && !TryAbort(producer))
            {
                Drop(producer);
            }

            return TransactionOutcome.Aborted;
        }
    }

    private static bool ProducerFenced(KafkaException ex) =>
        ex.Error.IsFatal
        || ex.Error.Code is ErrorCode.Local_Fenced or ErrorCode.ProducerFenced or ErrorCode.InvalidProducerEpoch
            or ErrorCode.InvalidProducerIdMapping or ErrorCode.TransactionalIdAuthorizationFailed;

    private static bool GenerationFenced(KafkaException ex) =>
        ex.Error.Code is ErrorCode.IllegalGeneration or ErrorCode.UnknownMemberId or ErrorCode.FencedInstanceId
            or ErrorCode.RebalanceInProgress;

    private bool TryAbort(IProducer<string, byte[]> producer)
    {
        try
        {
            producer.AbortTransaction(TransactionWait);
            return true;
        }
        catch (KafkaException ex)
        {
            logger.LogWarning("The abort failed ({Reason}); a new producer is made", ex.Error.Reason);
            return false;
        }
    }

    private void Drop(IProducer<string, byte[]> producer)
    {
        if (ReferenceEquals(_producer, producer))
        {
            _producer = null;
        }

        try
        {
            producer.Dispose();
        }
        catch (Exception ex) when (ex is KafkaException or ObjectDisposedException)
        {
            logger.LogDebug("Disposing a fenced producer: {Message}", ex.Message);
        }
    }

    private IProducer<string, byte[]> Create()
    {
        var producer = new ProducerBuilder<string, byte[]>(
                KafkaClients.TransactionalProducer(options.Value, TransactionalId, "rpg-verifier-worker"))
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .SetErrorHandler((_, error) => logger.LogDebug("Kafka producer: {Reason}", error.Reason))
            .Build();
        try
        {
            producer.InitTransactions(TransactionWait);   // fences an older producer with this id and aborts what it left open
            return producer;
        }
        catch
        {
            producer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates the job topics if missing (idempotent, like the API) and initialises the transactional producer, retrying until
    /// Kafka answers. The producer is made here, before any consumer subscribes, because <c>InitTransactions</c> is what aborts a
    /// transaction the previous process with this id left open (F1): until then the coordinator answers the group's offset
    /// fetch with UNSTABLE_OFFSET_COMMIT, and the restarted worker could not read its own partitions.
    /// </summary>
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
                    await Task.Run(() =>
                    {
                        lock (_transactionGate)
                        {
                            _producer ??= Create();
                        }
                    }, ct);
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
        lock (_transactionGate)
        {
            if (_producer is { } producer)
            {
                _producer = null;
                producer.Dispose();
            }
        }
    }
}
