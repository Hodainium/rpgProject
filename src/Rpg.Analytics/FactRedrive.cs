using Npgsql;
using Rpg.Contracts.Analytics;

namespace Rpg.Analytics;

/// <summary>
/// Spec game-analytics G8, F5: <c>POST /api/v1/analytics/admin/redrive</c> projects parked events again, from
/// <c>parked_events</c> (Postgres is the record, as K5 is for steps), in the order they were parked. Each one in its own
/// transaction, which also deletes its row: a success removes it, a failure leaves it with one more attempt and the new
/// reason. G6 makes a late projection correct.
/// </summary>
public sealed class FactRedrive(NpgsqlDataSource dataSource, AnalyticsMigrations migrations, FactProjector projector,
    Leaderboards leaderboards, AnalyticsMetrics metrics, ILogger<FactRedrive> logger)
{
    public async Task<RedriveResponse> RunAsync(Guid? eventId, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var ids = new List<Guid>();
        await using (var list = dataSource.CreateCommand(
            """
            SELECT event_id FROM parked_events WHERE $1::uuid IS NULL OR event_id = $1
            ORDER BY parked_at, topic, partition, "offset"
            """))
        {
            list.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = (object?)eventId ?? DBNull.Value });
            await using var reader = await list.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        var processed = 0;
        foreach (var id in ids)
        {
            if (await RedriveOneAsync(id, ct))
            {
                processed++;
            }
        }

        await using var count = dataSource.CreateCommand("SELECT count(*) FROM parked_events");
        var stillParked = (int)(long)(await count.ExecuteScalarAsync(ct))!;
        metrics.SetParked(stillParked);
        return new RedriveResponse(processed, stillParked);
    }

    private async Task<bool> RedriveOneAsync(Guid id, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        FactMessage message;
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            // Locked, so two redrives at once never project the same event twice (processed_events would drop it anyway).
            await using var select = new NpgsqlCommand(
                """
                SELECT topic, partition, "offset", key, value, headers::text FROM parked_events WHERE event_id = $1
                FOR UPDATE SKIP LOCKED
                """, connection, transaction);
            select.Parameters.Add(new NpgsqlParameter { Value = id });
            await using (var reader = await select.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct))
                {
                    return false;   // gone (another redrive) or being redriven
                }

                var topic = reader.GetString(0);
                message = new FactMessage(topic, TopicName(topic), reader.GetInt32(1), reader.GetInt64(2),
                    reader.IsDBNull(3) ? null : System.Text.Encoding.UTF8.GetBytes(reader.GetString(3)),
                    (byte[])reader.GetValue(4), FactMessage.ParseHeaders(reader.GetString(5)));
            }

            try
            {
                await using (var savepoint = new NpgsqlCommand("SAVEPOINT project", connection, transaction))
                {
                    await savepoint.ExecuteNonQueryAsync(ct);
                }

                var touches = new LeaderboardTouches();
                var result = await projector.ProjectAsync(connection, transaction, message, ct, touches);
                await using (var delete = new NpgsqlCommand("DELETE FROM parked_events WHERE event_id = $1", connection, transaction))
                {
                    delete.Parameters.Add(new NpgsqlParameter { Value = id });
                    await delete.ExecuteNonQueryAsync(ct);
                }

                await transaction.CommitAsync(ct);
                await leaderboards.WriteTouchesAsync(connection, touches, ct);   // G17: best effort, as after a batch
                metrics.Event(message.Name, message.Type ?? "unknown", result);
                logger.LogInformation("Redrove {EventId}: {Result}", id, result);
                return true;
            }
            catch (Exception ex) when (FactFailure.Classify(ex, ct) != FailureClass.Down && !ct.IsCancellationRequested)
            {
                await using (var rollback = new NpgsqlCommand("ROLLBACK TO SAVEPOINT project", connection, transaction))
                {
                    await rollback.ExecuteNonQueryAsync(ct);
                }

                await using (var update = new NpgsqlCommand(
                    "UPDATE parked_events SET attempts = attempts + 1, reason = $2 WHERE event_id = $1", connection, transaction))
                {
                    update.Parameters.Add(new NpgsqlParameter { Value = id });
                    update.Parameters.Add(new NpgsqlParameter { Value = FactParking.Truncate($"{ex.GetType().Name}: {ex.Message}") });
                    await update.ExecuteNonQueryAsync(ct);
                }

                await transaction.CommitAsync(ct);
                logger.LogWarning("Redrive of {EventId} failed again: {Message}", id, ex.Message);
                return false;
            }
        }
    }

    /// <summary>The unprefixed name (a metric label): the stored topic ends with one of the fact topics.</summary>
    private static string TopicName(string topic) =>
        new[] { Rpg.Contracts.Facts.FactTopics.RunActions, Rpg.Contracts.Facts.FactTopics.RunFacts,
                Rpg.Contracts.Facts.FactTopics.RunVerified }
            .FirstOrDefault(name => topic.EndsWith(name, StringComparison.Ordinal)) ?? topic;
}
