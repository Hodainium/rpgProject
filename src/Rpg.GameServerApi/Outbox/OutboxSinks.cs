using System.Text;
using Confluent.Kafka;
using Rpg.Contracts.Battle;
using Rpg.GameServerApi.Infrastructure;
using Rpg.Verification;

namespace Rpg.GameServerApi.Outbox;

/// <summary>A failure that retrying cannot fix: a row that cannot be serialised, an unknown topic, a message too large.</summary>
public sealed class OutboxPermanentException(string reason) : Exception(reason);

/// <summary>Where the relay sends rows of one destination. Throws on any failure; a transient one is simply retried.</summary>
public interface IOutboxSink
{
    string Destination { get; }

    Task PublishAsync(OutboxRow row, CancellationToken ct);
}

/// <summary>
/// Kafka: step jobs onto <c>verify.steps</c> (spec kafka-jobs 2, step 3), key <c>runId:stepNo</c>, the job JSON as value,
/// headers <c>message-id</c> (the row id), <c>x-attempt</c> 0 and <c>traceparent</c>. The idempotent producer with
/// <c>acks=all</c> waits for the delivery report: that is the confirm, then the relay marks the row. librdkafka retries a
/// send itself within <c>message.timeout.ms</c> (10 s) before this throws; the relay then backs the row off (transient).
/// </summary>
public sealed class KafkaOutboxSink(KafkaConnection kafka) : IOutboxSink
{
    public string Destination => OutboxDestination.Kafka;

    public async Task PublishAsync(OutboxRow row, CancellationToken ct)
    {
        if (row.Topic != VerifyTopics.Steps)
        {
            throw new OutboxPermanentException($"unknown topic '{row.Topic}'");
        }

        var value = Encoding.UTF8.GetBytes(row.PayloadJson);
        var job = VerifyKafka.ParseStepJob(value) ?? throw new OutboxPermanentException("the payload is not a step job");
        var message = new Message<string, byte[]>
        {
            Key = VerifyKafka.Key(job),
            Value = value,
            Headers = VerifyKafka.Headers(row.Id.ToString("D"), 0),
        };
        try
        {
            await kafka.Producer.ProduceAsync(kafka.Options.Topic(VerifyTopics.Steps), message, ct);
        }
        catch (ProduceException<string, byte[]> ex) when (ex.Error.Code is ErrorCode.MsgSizeTooLarge)
        {
            throw new OutboxPermanentException($"the job is too large for the broker ({ex.Error.Reason})");   // F16
        }
    }
}
