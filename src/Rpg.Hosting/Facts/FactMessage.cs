using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Npgsql;
using Rpg.Contracts.Facts;

namespace Rpg.Hosting.Facts;

/// <summary>What became of one consumed message (the <c>result</c> label of a consumer's event counter).</summary>
public static class FactResults
{
    public const string Processed = "processed";
    public const string Duplicate = "duplicate";
    public const string Parked = "parked";
    public const string Ignored = "ignored";
    public const string Unused = "unused";

    /// <summary>Spec data-retention F12: a partition's stored watermark was at or past its end (counted besides the message's own result).</summary>
    public const string WatermarkGap = "watermark_gap";

    /// <summary>
    /// Spec data-retention F12 (review): a message at or below its group's watermark whose partition end nobody knew, processed
    /// unchecked. Should almost never move; if it does for a message older than <c>ProcessedKeep</c>, a duplicate may have got past.
    /// </summary>
    public const string WatermarkUnknown = "watermark_unknown";

    /// <summary>
    /// Spec topic-ids TI4: a partition's stored watermark belongs to another life of its topic (a different topic id): the topic
    /// was recreated. Counted once per partition besides each message's own result; every message of the new topic is processed.
    /// </summary>
    public const string TopicRecreated = "topic_recreated";

    /// <summary>
    /// Spec topic-ids TI7: the broker did not say a topic's id (the describe failed or timed out). Counted once per failed describe;
    /// the consumer holds its batch and retries, it never handles a message without its topic's id.
    /// </summary>
    public const string TopicIdUnknown = "topic_id_unknown";
}

/// <summary>
/// Deterministic ids (spec game-analytics G5, 3.2): a name-based UUID, version 5 (SHA-1, RFC 9562), of a natural key. Every
/// service's facts use this one namespace (spec economy-split E14, 3.4); <c>Rpg.Verification.FactIds</c> names the run facts' keys.
/// </summary>
public static class DeterministicIds
{
    /// <summary>Our own namespace, fixed forever: changing it changes every id (a golden vector pins it).</summary>
    public static readonly Guid Namespace = Guid.Parse("3b0f6c3e-4b1d-4a63-9e1c-6a2f0c4b8d10");

    /// <summary>UUID v5 of the UTF-8 <paramref name="name"/> in <see cref="Namespace"/>.</summary>
    public static Guid Of(string name)
    {
        Span<byte> input = stackalloc byte[16 + Encoding.UTF8.GetByteCount(name)];
        Namespace.TryWriteBytes(input[..16], bigEndian: true, out _);
        Encoding.UTF8.GetBytes(name, input[16..]);
        Span<byte> hash = stackalloc byte[20];
        SHA1.HashData(input, hash);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);   // version 5
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);   // variant RFC 9562
        return new Guid(hash[..16], bigEndian: true);
    }
}

/// <summary>
/// One consumed fact message, as received: what the consumer projects, what <c>parked_events</c> keeps and the redrive reads
/// back. <see cref="Topic"/> is the topic's full (prefixed) name, <see cref="Name"/> its unprefixed name (a metric label).
/// </summary>
public sealed record FactMessage(string Topic, string Name, int Partition, long Offset, byte[]? Key, byte[] Value,
    IReadOnlyList<KeyValuePair<string, byte[]>> Headers)
{
    /// <summary>
    /// The partition's end (its next offset) as the consumer last saw it, when the message was received; null when unknown (a parked
    /// message read back, a test). Spec data-retention F12: a stored watermark at or past it is stale.
    /// </summary>
    public long? HighWatermark { get; init; }

    /// <summary>
    /// The topic's id (Kafka's base64 form, spec topic-ids TI2) when the message was handled: which life of the topic its offset
    /// belongs to. Stamped by the host; never null once the host hands a message to a handler with a watermark (TI7: it holds
    /// instead). Null on a parked message read back and on a consumer without a watermark (TI8).
    /// </summary>
    public string? TopicId { get; init; }

    public string? Header(string name)
    {
        for (var i = Headers.Count - 1; i >= 0; i--)
        {
            if (Headers[i].Key == name)
            {
                return Encoding.UTF8.GetString(Headers[i].Value);
            }
        }

        return null;
    }

    /// <summary>The <c>message-id</c> header; null when missing or not a uuid.</summary>
    public Guid? MessageId => Guid.TryParse(Header(FactTopics.MessageIdHeader), out var id) ? id : null;

    public string? Type => Header(FactTopics.TypeHeader);

    /// <summary>The id the message is known by: its <c>message-id</c>, or one derived from where it lies when it has none.</summary>
    public Guid EventId => MessageId ?? DeterministicIds.Of($"unreadable:{Topic}:{Partition}:{Offset}");

    /// <summary>When the change was made (<c>occurred-at</c>, unix ms), for the end-to-end delay; null when missing.</summary>
    public DateTimeOffset? OccurredAt =>
        long.TryParse(Header(FactTopics.OccurredAtHeader), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
            : null;

    public TopicPartition TopicPartition => new(Topic, new Partition(Partition));

    public static FactMessage From(ConsumeResult<byte[]?, byte[]?> result, string name) => new(result.Topic, name,
        result.Partition.Value, result.Offset.Value, result.Message.Key, result.Message.Value ?? [],
        (result.Message.Headers ?? []).Select(h => new KeyValuePair<string, byte[]>(h.Key, h.GetValueBytes() ?? [])).ToList());

    /// <summary>The headers as <c>parked_events.headers</c> stores them: <c>[{"key": …, "value": base64}]</c>.</summary>
    public string HeadersJson() => JsonSerializer.Serialize(Headers.Select(h => new StoredHeader(h.Key, Convert.ToBase64String(h.Value))));

    public static IReadOnlyList<KeyValuePair<string, byte[]>> ParseHeaders(string json) =>
        (JsonSerializer.Deserialize<List<StoredHeader>>(json) ?? [])
        .Select(h => new KeyValuePair<string, byte[]>(h.key, Convert.FromBase64String(h.value))).ToList();

    // Lower-case members: the stored JSON's own names.
#pragma warning disable IDE1006
    private sealed record StoredHeader(string key, string value);
#pragma warning restore IDE1006
}

/// <summary>A message that is wrong in itself (G8, "poison at once"): retrying it can never help.</summary>
public sealed class PoisonFactException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>How a failed fact is treated (G8).</summary>
public enum FailureClass
{
    /// <summary>Deterministic: parked on the first failure.</summary>
    PoisonNow,

    /// <summary>Maybe the content, maybe not: retried, parked after the consumer's <c>MaxAttempts</c>.</summary>
    PoisonAfterAttempts,

    /// <summary>A dependency is down: never parked, attempts not counted; the consumer pauses and retries with backoff.</summary>
    Down,
}

/// <summary>Spec game-analytics G8: the rule, by exception. Each class has a test (6.3).</summary>
public static class FactFailure
{
    /// <param name="stopping">The service's own stop token: a cancellation from it is not a dependency being down.</param>
    public static FailureClass Classify(Exception exception, CancellationToken stopping = default)
    {
        switch (exception)
        {
            case PoisonFactException or JsonException or NotSupportedException:
                return FailureClass.PoisonNow;
            case PostgresException postgres:
                return postgres.SqlState switch
                {
                    { } s when s.StartsWith("08", StringComparison.Ordinal) || s.StartsWith("40", StringComparison.Ordinal)
                        || s.StartsWith("28", StringComparison.Ordinal) || s == "3D000"
                        || s.StartsWith("53", StringComparison.Ordinal) || s.StartsWith("57P", StringComparison.Ordinal) =>
                        FailureClass.Down,
                    _ => FailureClass.PoisonAfterAttempts,   // 22 (data), 23 (integrity) and every other server error
                };
            case NpgsqlException npgsql when npgsql.IsTransient:
                return FailureClass.Down;
            case TimeoutException or SocketException:
                return FailureClass.Down;
            case OperationCanceledException when !stopping.IsCancellationRequested:
                return FailureClass.Down;
        }

        // A wrapper (an aggregate, an I/O error around a socket) is classified by what it wraps.
        return exception.InnerException is { } inner && Classify(inner, stopping) == FailureClass.Down
            ? FailureClass.Down
            : FailureClass.PoisonAfterAttempts;
    }
}
