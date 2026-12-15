using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Rpg.Hosting.Facts;

/// <summary>
/// Spec data-retention DR6: the highest applied offset of a consumer group per topic and partition, kept in the consumer's own
/// database (<see cref="FactConsumerSettings{THandler}.OffsetsTable"/>, migration of each service) and written in the handler's
/// batch transaction. A message at or below it was applied before: the handler skips it (<c>duplicate</c>), whether or not its
/// processed-event row still exists (DR5 deletes those after <c>Retention:ProcessedKeep</c>). Kafka's committed offset stays the fast
/// path; the watermark is what makes a group reset to the topic's start harmless ("offsets stored with the data").
/// <para>
/// The handler owns its transaction (Runs' verdict consumer even applies one per message), so the host hands the handler its
/// group's watermark with each batch (<see cref="IFactHandler.HandleBatchAsync(IReadOnlyList{FactMessage}, IFactWatermark, CancellationToken)"/>)
/// and the handler opens the gate in its transaction: <c>var gate = await watermark.BeginAsync(...)</c> first, skip each message
/// <see cref="FactWatermarkGate.Applied"/> names, <see cref="FactWatermarkGate.AdvanceAsync"/> before the commit. The redrive
/// (<see cref="IFactHandler.HandleAsync"/>) never asks: a parked message is behind the watermark by design (F6), and its parked row,
/// deleted in the redrive's transaction, is its guard.
/// </para>
/// No table configured (Runs' verdicts): the gate skips nothing and writes nothing.
/// </summary>
public sealed class FactWatermark<THandler>(FactConsumerSettings<THandler> settings, ILogger<FactWatermark<THandler>> logger)
    : IFactWatermark, IFactWatermarkStore where THandler : IFactHandler
{
    private readonly string? _table = settings.OffsetsTable is { } table ? SqlName.Quoted(table) : null;

    /// <summary>
    /// Reads, and locks, the watermarks of the batch's partitions inside the handler's transaction. Call it first, before the
    /// handler reads or writes anything else.
    /// </summary>
    public async Task<FactWatermarkGate> BeginAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<FactMessage> batch, CancellationToken ct)
    {
        var gate = new FactWatermarkGate(this, connection, transaction, batch);
        if (_table is null || batch.Count == 0)
        {
            return gate;
        }

        var partitions = batch.Select(m => (m.Topic, m.Partition)).Distinct().ToList();
        await using var select = new NpgsqlCommand(
            $"""
            SELECT topic, partition, applied_offset FROM {_table}
            WHERE group_name = $1 AND (topic, partition) IN (SELECT * FROM unnest($2::text[], $3::int[]))
            ORDER BY topic, partition
            FOR UPDATE
            """, connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = settings.ConsumerGroup });
        select.Parameters.Add(new NpgsqlParameter { Value = partitions.Select(p => p.Topic).ToArray() });
        select.Parameters.Add(new NpgsqlParameter { Value = partitions.Select(p => p.Partition).ToArray() });
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            gate.Stored[(reader.GetString(0), reader.GetInt32(1))] = reader.GetInt64(2);
        }

        return gate;
    }

    async Task IFactWatermarkStore.AdvanceAsync(FactWatermarkGate gate, CancellationToken ct)
    {
        if (_table is null || gate.Batch.Count == 0)
        {
            return;
        }

        var highest = gate.Batch.GroupBy(m => (m.Topic, m.Partition)).Select(g => (g.Key.Topic, g.Key.Partition, Offset: g.Max(m => m.Offset)))
            .ToList();
        await using var upsert = new NpgsqlCommand(
            $"""
            INSERT INTO {_table} AS w (group_name, topic, partition, applied_offset, updated_at)
            SELECT $1, t, p, o, now() FROM unnest($2::text[], $3::int[], $4::bigint[]) AS u (t, p, o)
            ON CONFLICT (group_name, topic, partition) DO UPDATE
              SET applied_offset = CASE WHEN (EXCLUDED.topic, EXCLUDED.partition) IN (SELECT * FROM unnest($5::text[], $6::int[]))
                                        THEN EXCLUDED.applied_offset
                                        ELSE GREATEST(w.applied_offset, EXCLUDED.applied_offset) END,
                  updated_at = EXCLUDED.updated_at
            """, gate.Connection, gate.Transaction);
        upsert.Parameters.Add(new NpgsqlParameter { Value = settings.ConsumerGroup });
        upsert.Parameters.Add(new NpgsqlParameter { Value = highest.Select(h => h.Topic).ToArray() });
        upsert.Parameters.Add(new NpgsqlParameter { Value = highest.Select(h => h.Partition).ToArray() });
        upsert.Parameters.Add(new NpgsqlParameter { Value = highest.Select(h => h.Offset).ToArray() });
        // A gap (F12): the stored watermark is stale (the topic was recreated), so it is set to this batch's offsets, not kept.
        upsert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = gate.Gaps.Select(g => g.Topic).ToArray() });
        upsert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = gate.Gaps.Select(g => g.Partition).ToArray() });
        await upsert.ExecuteNonQueryAsync(ct);
    }

    void IFactWatermarkStore.Gap(FactMessage message, long stored)
    {
        logger.LogError(
            "The {Name} watermark of {Topic} [{Partition}] is {Stored}, at or past the partition's end {End}: the topic was recreated " +
            "or the table is stale. Processing the message (its processed-event row still guards it) and resetting the watermark",
            settings.Name, message.Topic, message.Partition, stored, message.HighWatermark);
        settings.Metrics.Event(message.Name, message.Type ?? "unknown", FactResults.WatermarkGap);
    }

    void IFactWatermarkStore.Unknown(FactMessage message, long stored)
    {
        logger.LogWarning(
            "The end of {Topic} [{Partition}] is unknown (neither librdkafka nor the broker answered): offset {Offset} is at or below " +
            "the {Name} watermark {Stored}, processed unchecked (its processed-event row still guards it)",
            message.Topic, message.Partition, message.Offset, settings.Name, stored);
        settings.Metrics.Event(message.Name, message.Type ?? "unknown", FactResults.WatermarkUnknown);
    }
}

/// <summary>
/// A consumer group's watermark as its handler sees it (spec data-retention DR6): <see cref="FactWatermark{THandler}"/>, registered
/// by <see cref="FactConsumerServices.AddFactConsumer{THandler}"/> and passed by the host with each batch. Not generic, so a handler
/// class shared by two groups (Economy's payouts and run locks, the Inbox's two groups) gets the one of the group it is hosted in.
/// </summary>
public interface IFactWatermark
{
    Task<FactWatermarkGate> BeginAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<FactMessage> batch,
        CancellationToken ct);
}

/// <summary>No watermark: the gate skips nothing and writes nothing (a handler built by a test without a consumer).</summary>
public sealed class NoFactWatermark : IFactWatermark, IFactWatermarkStore
{
    public static readonly NoFactWatermark Instance = new();

    private NoFactWatermark()
    {
    }

    public Task<FactWatermarkGate> BeginAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<FactMessage> batch,
        CancellationToken ct) => Task.FromResult(new FactWatermarkGate(this, connection, transaction, batch));

    Task IFactWatermarkStore.AdvanceAsync(FactWatermarkGate gate, CancellationToken ct) => Task.CompletedTask;

    void IFactWatermarkStore.Gap(FactMessage message, long stored)
    {
    }

    void IFactWatermarkStore.Unknown(FactMessage message, long stored)
    {
    }
}

/// <summary>What a gate needs of its <see cref="FactWatermark{THandler}"/> (not generic, so the gate is not either).</summary>
internal interface IFactWatermarkStore
{
    Task AdvanceAsync(FactWatermarkGate gate, CancellationToken ct);

    void Gap(FactMessage message, long stored);

    void Unknown(FactMessage message, long stored);
}

/// <summary>One batch's view of the watermark (spec data-retention DR6), from <see cref="FactWatermark{THandler}.BeginAsync"/>.</summary>
public sealed class FactWatermarkGate
{
    private readonly IFactWatermarkStore _store;

    internal FactWatermarkGate(IFactWatermarkStore store, NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<FactMessage> batch)
    {
        _store = store;
        Connection = connection;
        Transaction = transaction;
        Batch = batch;
    }

    internal NpgsqlConnection Connection { get; }
    internal NpgsqlTransaction Transaction { get; }
    internal IReadOnlyList<FactMessage> Batch { get; }
    internal Dictionary<(string Topic, int Partition), long> Stored { get; } = [];
    internal HashSet<(string Topic, int Partition)> Gaps { get; } = [];

    /// <summary>
    /// True when the message was applied before (at or below its partition's watermark): skip it, as a <c>duplicate</c>. A watermark
    /// at or past the partition's end (F12, <c>watermark_gap</c>) cannot be right: it is reported once and the message is processed.
    /// With the partition's end unknown (<see cref="FactMessage.HighWatermark"/> null: neither librdkafka nor the broker said) the
    /// message is processed too: a skip there could lose an effect for good, a duplicate is still caught by its receipt.
    /// </summary>
    public bool Applied(FactMessage message)
    {
        var key = (message.Topic, message.Partition);
        if (!Stored.TryGetValue(key, out var stored) || message.Offset > stored)
        {
            return false;
        }

        if (Gaps.Contains(key))
        {
            return false;
        }

        if (message.HighWatermark is not (>= 0 and var end))
        {
            _store.Unknown(message, stored);   // counted: processed without the check
            return false;
        }

        if (stored >= end)
        {
            Gaps.Add(key);
            _store.Gap(message, stored);
            return false;
        }

        return true;
    }

    /// <summary>Raises each partition's watermark to the batch's last offset, in the handler's transaction (before its commit).</summary>
    public Task AdvanceAsync(CancellationToken ct) => _store.AdvanceAsync(this, ct);
}
