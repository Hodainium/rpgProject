using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Hosting.Kafka;

namespace Rpg.Hosting.Facts;

/// <summary>
/// Spec game-analytics G8, F5 (shared since spec economy-split E14): a message that failed for its content is parked: a row in
/// the consumer's parked table (the record the redrive reads), then a copy on its dead-letter topic with an <c>x-reason</c>
/// header (for inspection and the alert; best effort, Postgres is the record). Parking writes Postgres, so during an outage it
/// fails and the caller treats the message as down (the backstop).
/// </summary>
public sealed class FactParking<THandler>(FactConsumerSettings<THandler> settings, IOptions<KafkaOptions> kafka,
    ILogger<FactParking<THandler>> logger) : IDisposable where THandler : IFactHandler
{
    private readonly string _table = SqlName.Quoted(settings.ParkedTable);

    private readonly Lazy<IProducer<byte[]?, byte[]>> _producer = new(() =>
        new ProducerBuilder<byte[]?, byte[]>(KafkaClients.Producer(kafka.Value, settings.DeadLetterClientId))
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .Build());

    /// <summary>Writes the row (once: a message parked again keeps its first row), then the dead letter.</summary>
    /// <param name="deadLetter">False: the row only (a restore from the lake, spec data-lake DL9, never writes to Kafka).</param>
    public async Task ParkAsync(FactMessage message, string reason, int attempts, CancellationToken ct, bool deadLetter = true)
    {
        await settings.Migrations.EnsureMigratedAsync(ct);
        await using (var command = settings.DataSource.CreateCommand(
            $"""
            INSERT INTO {_table} (event_id, topic, partition, "offset", type, key, value, headers, reason, attempts)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8::jsonb, $9, $10) ON CONFLICT (event_id) DO NOTHING
            """))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = message.EventId });
            command.Parameters.Add(new NpgsqlParameter { Value = message.Topic });
            command.Parameters.Add(new NpgsqlParameter { Value = message.Partition });
            command.Parameters.Add(new NpgsqlParameter { Value = message.Offset });
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)message.Type ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter
            {
                // text refuses NUL (22021): a key is a player id, so a NUL only comes with a malformed message.
                Value = message.Key is null ? DBNull.Value : System.Text.Encoding.UTF8.GetString(message.Key).Replace('\0', '\uFFFD'),
            });
            command.Parameters.Add(new NpgsqlParameter { Value = message.Value });
            command.Parameters.Add(new NpgsqlParameter { Value = message.HeadersJson() });
            command.Parameters.Add(new NpgsqlParameter { Value = Truncate(reason) });
            command.Parameters.Add(new NpgsqlParameter { Value = attempts });
            await command.ExecuteNonQueryAsync(ct);
        }

        logger.LogWarning("Parked {EventId} ({Type}) from {Topic}[{Partition}]@{Offset} after {Attempts} attempt(s): {Reason}",
            message.EventId, message.Type, message.Topic, message.Partition, message.Offset, attempts, reason);
        if (!deadLetter)
        {
            return;
        }

        try
        {
            var headers = new Headers();
            foreach (var header in message.Headers)
            {
                headers.Add(header.Key, header.Value);
            }

            headers.Add(FactTopics.ReasonHeader, System.Text.Encoding.UTF8.GetBytes(Truncate(reason)));
            // Fire and forget: a slow broker or a missing dead-letter topic must not hold the consumer thread past
            // max.poll.interval.ms (one wait per parked message); the delivery report counts a failure.
            var eventId = message.EventId;
            _producer.Value.Produce(kafka.Value.Topic(settings.DeadLetterTopic),
                new Message<byte[]?, byte[]> { Key = message.Key, Value = message.Value, Headers = headers }, report =>
                {
                    if (report.Error.IsError)
                    {
                        settings.Metrics.DlqFailure();
                        logger.LogWarning("The dead letter of {EventId} was not produced ({Reason}); {Table} holds it",
                            eventId, report.Error.Reason, _table);
                    }
                });
        }
        catch (Exception ex) when (ex is KafkaException or ProduceException<byte[]?, byte[]>)
        {
            settings.Metrics.DlqFailure();
            logger.LogWarning("The dead letter of {EventId} was not produced ({Message}); {Table} holds it", message.EventId,
                ex.Message, _table);
        }
    }

    public static string Truncate(string reason) => reason.Length <= 500 ? reason : reason[..500];

    public void Dispose()
    {
        if (_producer.IsValueCreated)
        {
            _producer.Value.Flush(TimeSpan.FromSeconds(2));
            _producer.Value.Dispose();
        }
    }
}
