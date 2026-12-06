using System.Globalization;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Rpg.Contracts.Facts;
using Rpg.Hosting.Facts;
using Rpg.Hosting.Kafka;

namespace Rpg.Hosting.Outbox;

/// <summary>A failure that retrying cannot fix: a row that cannot be serialised, an unknown topic, a message too large.</summary>
public sealed class OutboxPermanentException(string reason) : Exception(reason);

/// <summary>Where the relay sends rows of one destination. Throws on any failure; a transient one is simply retried.</summary>
public interface IOutboxSink
{
    string Destination { get; }

    Task PublishAsync(OutboxRow row, CancellationToken ct);
}

/// <summary>The service's Kafka producer, as the sink needs it (Runs: its <c>KafkaConnection</c>).</summary>
public interface IOutboxKafka
{
    KafkaOptions Options { get; }

    /// <summary>The idempotent producer with <c>acks=all</c> (<see cref="KafkaClients.Producer"/>).</summary>
    IProducer<string, byte[]> Producer { get; }

    /// <summary>Whether <paramref name="topic"/> (unprefixed) has been missing for at least <paramref name="span"/> (game-analytics F14).</summary>
    bool MissingFor(string topic, TimeSpan span);
}

/// <summary>
/// What a service's outbox publishes (spec economy-split E14): its fact topics (rows of fact envelopes, game-analytics 3.3) and
/// its job topics, each with the function that turns a row into its message (it throws <see cref="OutboxPermanentException"/>
/// for a payload it cannot read). A row for any other topic is dead-lettered.
/// </summary>
public sealed class KafkaOutboxRouting
{
    /// <summary>Unprefixed fact topics.</summary>
    public required IReadOnlySet<string> FactTopics { get; init; }

    /// <summary>Unprefixed job topics and their message builders.</summary>
    public IReadOnlyDictionary<string, Func<OutboxRow, Message<string, byte[]>>> Jobs { get; init; } =
        new Dictionary<string, Func<OutboxRow, Message<string, byte[]>>>();
}

/// <summary>
/// Kafka. A job row (Runs: a step job onto <c>verify.steps</c>, spec kafka-jobs 2, step 3) becomes the one message its
/// <see cref="KafkaOutboxRouting.Jobs"/> builder makes; a fact row becomes one message per envelope. The idempotent producer
/// with <c>acks=all</c> waits for the delivery report: that is the confirm, then the relay marks the row. librdkafka retries a
/// send itself within <c>message.timeout.ms</c> (10 s) before this throws; the relay then backs the row off (transient).
/// Shared since spec economy-split E14.
/// </summary>
public sealed class KafkaOutboxSink(IOutboxKafka kafka, KafkaOutboxRouting routing) : IOutboxSink
{
    public string Destination => OutboxDestination.Kafka;

    /// <summary>How long a fact topic must be missing before its rows park (F14): longer than a few metadata checks (2 s each).</summary>
    public static readonly TimeSpan MissingTopicGrace = TimeSpan.FromSeconds(10);

    public async Task PublishAsync(OutboxRow row, CancellationToken ct)
    {
        if (routing.FactTopics.Contains(row.Topic))
        {
            await PublishFactsAsync(row, ct);
            return;
        }

        if (!routing.Jobs.TryGetValue(row.Topic, out var build))
        {
            throw new OutboxPermanentException($"unknown topic '{row.Topic}'");
        }

        Message<string, byte[]> message;
        try
        {
            message = build(row);
        }
        catch (Exception ex) when (ex is not (OutboxPermanentException or OperationCanceledException))
        {
            // A builder only reads the row: whatever it throws, the payload is unreadable and will stay so.
            throw new OutboxPermanentException($"the job cannot be built: {ex.GetType().Name}: {ex.Message}");
        }
        try
        {
            await kafka.Producer.ProduceAsync(kafka.Options.Topic(row.Topic), message, ct);
        }
        catch (ProduceException<string, byte[]> ex) when (ex.Error.Code is ErrorCode.MsgSizeTooLarge)
        {
            throw new OutboxPermanentException($"the job is too large for the broker ({ex.Error.Reason})");   // F16
        }
    }

    /// <summary>
    /// Spec game-analytics 3.3: a fact row's payload is one envelope, or (<c>RunActionAccepted</c>, <c>ActionVerified</c>) a JSON
    /// array of them, one Kafka message each (G4). Every message is keyed by the row's key (the player id) and carries its own
    /// envelope's id. The row counts as published only when every delivery report is in; a failure partway throws and the relay
    /// republishes the whole row with the same ids (F12: consumers dedupe by id).
    /// </summary>
    private async Task PublishFactsAsync(OutboxRow row, CancellationToken ct)
    {
        List<Message<string, byte[]>> messages;
        try
        {
            using var document = JsonDocument.Parse(row.PayloadJson);
            var root = document.RootElement;
            messages = root.ValueKind == JsonValueKind.Array
                ? [.. root.EnumerateArray().Select(e => FactMessage(row, e))]
                : [FactMessage(row, root)];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new OutboxPermanentException($"the payload is not a fact envelope: {ex.Message}");
        }

        if (messages.Count == 0)
        {
            return;   // nothing to say (never written: an empty upload writes no row)
        }

        // Spec game-analytics F14: a fact topic that is gone parks its rows (redriven once it is recreated). A transient failure
        // would wait out message.timeout.ms per row and, three in a row, end the relay pass for the jobs behind them too
        // (the shared kafka destination). Gone means missing over several checks: one metadata answer with an error (a leader
        // election) parks nothing; until then the produce fails as transient.
        if (kafka.MissingFor(row.Topic, MissingTopicGrace))
        {
            throw new OutboxPermanentException($"the fact topic '{row.Topic}' is missing");
        }

        var topic = kafka.Options.Topic(row.Topic);
        // Produced together, awaited together: the idempotent producer keeps their order in the partition.
        var all = Task.WhenAll(messages.Select(m => kafka.Producer.ProduceAsync(topic, m, ct)));
        try
        {
            await all;
        }
        catch (Exception) when (all.Exception?.InnerExceptions.OfType<ProduceException<string, byte[]>>()
                                    .FirstOrDefault(e => e.Error.Code is ErrorCode.MsgSizeTooLarge) is { } tooLarge)
        {
            // Any one message too large parks the row, whichever failure came first (it would never go through).
            throw new OutboxPermanentException($"a fact is too large for the broker ({tooLarge.Error.Reason})");
        }

        FactMetrics.MessagesPublished(row.Type, messages.Count);
    }

    private static Message<string, byte[]> FactMessage(OutboxRow row, JsonElement envelope)
    {
        if (envelope.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("an envelope is not an object");
        }

        var eventId = envelope.GetProperty("eventId").GetGuid();
        var type = envelope.GetProperty("type").GetString() ?? throw new FormatException("no type");
        var version = envelope.GetProperty("schemaVersion").GetInt32();
        var occurredAt = envelope.GetProperty("occurredAt").GetDateTimeOffset();
        var headers = new Headers
        {
            { FactTopics.MessageIdHeader, Encoding.UTF8.GetBytes(eventId.ToString("D")) },
            { FactTopics.TypeHeader, Encoding.UTF8.GetBytes(type) },
            { FactTopics.SchemaVersionHeader, Encoding.UTF8.GetBytes(version.ToString(CultureInfo.InvariantCulture)) },
            {
                FactTopics.OccurredAtHeader,
                Encoding.UTF8.GetBytes(occurredAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))
            },
        };
        if (row.TraceParent is { } trace)
        {
            headers.Add(FactTopics.TraceParentHeader, Encoding.UTF8.GetBytes(trace));
        }

        return new Message<string, byte[]>
        {
            Key = row.Key,
            Value = Encoding.UTF8.GetBytes(envelope.GetRawText()),
            Headers = headers,
        };
    }
}
