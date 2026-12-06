using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Verification;

namespace Rpg.Analytics;

/// <summary>
/// One consumed fact message, as received: what the consumer projects, what <c>parked_events</c> keeps and the redrive reads
/// back. <see cref="Topic"/> is the topic's full (prefixed) name, <see cref="Name"/> its unprefixed name (a metric label).
/// </summary>
public sealed record FactMessage(string Topic, string Name, int Partition, long Offset, byte[]? Key, byte[] Value,
    IReadOnlyList<KeyValuePair<string, byte[]>> Headers)
{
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
    public Guid EventId => MessageId ?? FactIds.Of($"unreadable:{Topic}:{Partition}:{Offset}");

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

/// <summary>How a failed projection is treated (G8).</summary>
public enum FailureClass
{
    /// <summary>Deterministic: parked on the first failure.</summary>
    PoisonNow,

    /// <summary>Maybe the content, maybe not: retried, parked after <c>Analytics:MaxAttempts</c>.</summary>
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
