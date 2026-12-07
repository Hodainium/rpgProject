using Microsoft.Extensions.Logging;
using Npgsql;

namespace Rpg.Hosting.Facts;

/// <param name="Redriven">Parked messages handled this time (and removed).</param>
/// <param name="StillParked">Rows left in the parked table.</param>
public sealed record FactRedriveResult(int Redriven, int StillParked);

/// <summary>
/// Spec game-analytics G8, F5 (shared since spec economy-split E14): handles parked messages again, from the consumer's parked
/// table (Postgres is the record, as K5 is for steps), in the order they were parked. Each one in its own transaction, which
/// also deletes its row: a success removes it, a failure leaves it with one more attempt and the new reason. The service maps
/// it to its own admin endpoint.
/// </summary>
public sealed class FactRedrive<THandler>(FactConsumerSettings<THandler> settings, THandler handler,
    ILogger<FactRedrive<THandler>> logger) where THandler : IFactHandler
{
    private readonly string _table = SqlName.Quoted(settings.ParkedTable);

    public async Task<FactRedriveResult> RunAsync(Guid? eventId, CancellationToken ct)
    {
        await settings.Migrations.EnsureMigratedAsync(ct);
        var ids = new List<Guid>();
        await using (var list = settings.DataSource.CreateCommand(
            $"""
            SELECT event_id FROM {_table} WHERE $1::uuid IS NULL OR event_id = $1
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

        await using var count = settings.DataSource.CreateCommand($"SELECT count(*) FROM {_table}");
        var stillParked = (int)(long)(await count.ExecuteScalarAsync(ct))!;
        settings.Metrics.SetParked(stillParked);
        return new FactRedriveResult(processed, stillParked);
    }

    private async Task<bool> RedriveOneAsync(Guid id, CancellationToken ct)
    {
        await using var connection = await settings.DataSource.OpenConnectionAsync(ct);
        FactMessage message;
        using var factTally = FactTally.Begin();
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            // Locked, so two redrives at once never handle the same event twice (the processed-event table would drop it anyway).
            await using var select = new NpgsqlCommand(
                $"""
                SELECT topic, partition, "offset", key, value, headers::text FROM {_table} WHERE event_id = $1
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
                await using (var savepoint = new NpgsqlCommand("SAVEPOINT handle", connection, transaction))
                {
                    await savepoint.ExecuteNonQueryAsync(ct);
                }

                var handled = await handler.HandleAsync(connection, transaction, message, ct);
                await using (var delete = new NpgsqlCommand($"DELETE FROM {_table} WHERE event_id = $1", connection, transaction))
                {
                    delete.Parameters.Add(new NpgsqlParameter { Value = id });
                    await delete.ExecuteNonQueryAsync(ct);
                }

                await transaction.CommitAsync(ct);
                factTally.Commit();   // the fact counters, now the transaction committed
                settings.Metrics.Event(message.Name, message.Type ?? "unknown", handled.Result);
                logger.LogInformation("Redrove {EventId}: {Result}", id, handled.Result);
                await AfterCommitAsync(handled, connection, id, ct);
                return true;
            }
            catch (Exception ex) when (FactFailure.Classify(ex, ct) != FailureClass.Down && !ct.IsCancellationRequested)
            {
                await using (var rollback = new NpgsqlCommand("ROLLBACK TO SAVEPOINT handle", connection, transaction))
                {
                    await rollback.ExecuteNonQueryAsync(ct);
                }

                factTally.Discard();   // its facts were rolled back with it

                await using (var update = new NpgsqlCommand(
                    $"UPDATE {_table} SET attempts = attempts + 1, reason = $2 WHERE event_id = $1", connection, transaction))
                {
                    update.Parameters.Add(new NpgsqlParameter { Value = id });
                    update.Parameters.Add(new NpgsqlParameter
                    {
                        Value = FactParking<THandler>.Truncate($"{ex.GetType().Name}: {ex.Message}"),
                    });
                    await update.ExecuteNonQueryAsync(ct);
                }

                await transaction.CommitAsync(ct);
                factTally.Commit();   // the fact counters, now the transaction committed
                logger.LogWarning("Redrive of {EventId} failed again: {Message}", id, ex.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// Best effort (the interface's promise, enforced here): the row is redriven and committed, so a failure after the commit
    /// is logged and never turns into a failed redrive or stops the rest of the run.
    /// </summary>
    private async Task AfterCommitAsync(FactHandled handled, NpgsqlConnection connection, Guid id, CancellationToken ct)
    {
        if (handled.AfterCommit is not { } after)
        {
            return;
        }

        try
        {
            await after(connection, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Redrove {EventId}, but its after-commit work failed: {Message}", id, ex.Message);
        }
    }

    /// <summary>The unprefixed name (a metric label): the stored topic ends with one of the consumer's topics.</summary>
    private string TopicName(string topic) =>
        settings.Topics.FirstOrDefault(name => topic.EndsWith(name, StringComparison.Ordinal)) ?? topic;
}
