using System.Diagnostics;
using Npgsql;
using NpgsqlTypes;

namespace Rpg.Hosting.Outbox;

/// <summary>Where an outbox row goes. Only Kafka since spec kafka-jobs: the outbox carries verification jobs.</summary>
public static class OutboxDestination
{
    public const string Kafka = "kafka";
}

/// <summary>One row to write to the outbox (spec settlement-outbox 3.2).</summary>
/// <param name="Id">The row id (the Kafka <c>message-id</c> header).</param>
/// <param name="Topic">The Kafka topic, unprefixed (the sink adds <c>Kafka:TopicPrefix</c>).</param>
/// <param name="Key">The ordering scope (the job's battle or step).</param>
/// <param name="PayloadJson">The message body, as JSON text (the job).</param>
/// <param name="TraceParent">W3C <c>traceparent</c> to store; null = the writing code's <c>Activity.Current</c> (spec economy-rewards 3.8).</param>
public sealed record OutboxMessage(Guid Id, string Destination, string Topic, string Key, string Type, string PayloadJson,
    string? TraceParent = null);

/// <summary>
/// Writes outbox rows inside the caller's transaction, so a row exists exactly when the change it announces committed
/// (spec settlement-outbox 2.1, 2.2). Nothing is ever published from request or worker code. Shared since spec economy-split
/// E14: each service writes its own outbox table (Runs: <c>outbox</c>), drained by its own <see cref="OutboxRelay"/>.
/// <para>
/// Order: the relay publishes a key's rows in <c>seq</c> order and never leases a row while an earlier row of its key is
/// unpublished. But <c>seq</c> is drawn at insert and the relay sees only committed rows, so two transactions writing one
/// key could commit in the other order. The insert therefore takes a SHARED transaction-scoped advisory lock on
/// (destination, key) before it draws <c>seq</c>, held until the transaction ends; the relay leases a key's rows only when
/// it gets the EXCLUSIVE lock with a try (<c>OutboxStore.LeaseAsync</c>), i.e. when no writer of the key is still open.
/// Writers never wait for each other (shared locks), and the relay never waits at all, so this adds no deadlock.
/// </para>
/// </summary>
public static class OutboxWriter
{
    /// <summary>The <c>traceparent</c> a row stores: its own, else the writing code's current span (inside a fact consumer, the
    /// batch span: spec observability O5b).</summary>
    public static string? TraceParentOf(OutboxMessage message) => message.TraceParent ?? Activity.Current?.Id;

    /// <param name="skipIfExists">Spec game-analytics 3.3: a row whose id is already stored is skipped (<c>ON CONFLICT (id) DO
    /// NOTHING</c>). Facts have deterministic ids (G5), so the same fact written twice is one row.</param>
    /// <param name="table">The service's outbox table (Runs: <see cref="OutboxOptions.DefaultTable"/>); its advisory locks are
    /// named after it (<see cref="OutboxStore"/>).</param>
    /// <returns>True when the row was inserted.</returns>
    public static async Task<bool> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OutboxMessage message,
        CancellationToken ct, bool skipIfExists = false, string table = OutboxOptions.DefaultTable)
    {
        await using var command = new NpgsqlCommand(
            $"""
            WITH key_lock AS (
              SELECT pg_advisory_xact_lock_shared(hashtextextended('{SqlName.Checked(table)}:' || $2::text || ':' || $4::text, 0)))
            INSERT INTO {SqlName.Quoted(table)} (id, destination, topic, key, type, payload, traceparent)
            SELECT $1, $2, $3, $4, $5, $6, $7 FROM key_lock
            """ + (skipIfExists ? " ON CONFLICT (id) DO NOTHING" : ""), connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = message.Id });
        command.Parameters.Add(new NpgsqlParameter { Value = message.Destination });
        command.Parameters.Add(new NpgsqlParameter { Value = message.Topic });
        command.Parameters.Add(new NpgsqlParameter { Value = message.Key });
        command.Parameters.Add(new NpgsqlParameter { Value = message.Type });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = message.PayloadJson });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)TraceParentOf(message) ?? DBNull.Value });
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }
}
