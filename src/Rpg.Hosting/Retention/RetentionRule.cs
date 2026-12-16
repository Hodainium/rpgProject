using Npgsql;

namespace Rpg.Hosting.Retention;

/// <summary>
/// One retention rule (spec data-retention 3.3): what a pass of <see cref="RetentionHost"/> does to one kind of row, a batch at a
/// time. <see cref="RunBatch"/> changes at most <see cref="RetentionContext.BatchSize"/> keys inside the host's transaction (which
/// already holds the rule's lease) and returns how many it took; fewer than the batch size ends the pass. It selects with
/// <c>FOR UPDATE SKIP LOCKED</c>, so a row a live transaction holds is left for the next pass, and it is idempotent: run twice (a
/// crash before the commit, F2), it changes nothing more. <see cref="CountBacklog"/> counts what is still eligible, up to
/// <see cref="RetentionContext.BacklogCap"/>; under <c>Retention:DryRun</c> it is all the host runs (DR13).
/// </summary>
/// <param name="Name">A plain lower-case name (a metric label and the lease's key).</param>
public sealed record RetentionRule(string Name, Func<RetentionContext, CancellationToken, Task<int>> RunBatch,
    Func<RetentionContext, CancellationToken, Task<long>> CountBacklog)
{
    /// <summary>
    /// Every table the rule deletes rows from, or <c>table.column</c> it clears (F11: the guard test fails when one of them is a
    /// record table of spec 1.1). A rule that only adds (Economy's <c>gift_expiry</c> sets <c>expired_at</c> and writes a fact)
    /// names none.
    /// </summary>
    public required IReadOnlyList<string> Tables { get; init; }

    /// <summary>The <c>result</c> label of what <see cref="RunBatch"/> returns (a <see cref="RetentionResults"/> value).</summary>
    public string Result { get; init; } = RetentionResults.Deleted;

    /// <summary>
    /// Keys per batch for this rule, read at each pass; null (or under 1) uses <c>Retention:BatchSize</c>. For a rule whose key is
    /// heavy (Runs' compaction: one run is about 30 checkpoint rows), so one transaction stays small.
    /// </summary>
    public Func<int>? BatchSize { get; init; }
}

/// <summary>The <c>result</c> label of <c>rpg_retention_rows_total</c> (spec data-retention 5): a small fixed set.</summary>
public static class RetentionResults
{
    public const string Deleted = "deleted";
    public const string Compacted = "compacted";
    public const string Expired = "expired";
    public const string WouldDelete = "would_delete";
    public const string Busy = "busy";
    public const string Leased = "leased";
}

/// <summary>What a rule's batch sees: the host's connection and transaction, the pass's clock and sizes.</summary>
public sealed class RetentionContext
{
    private readonly Dictionary<string, int> _counted = new(StringComparer.Ordinal);

    internal RetentionContext(NpgsqlConnection connection, NpgsqlTransaction transaction, DateTimeOffset now, int batchSize,
        long backlogCap, Dictionary<string, object?> passState)
    {
        Connection = connection;
        Transaction = transaction;
        Now = now;
        BatchSize = batchSize;
        BacklogCap = backlogCap;
        PassState = passState;
    }

    public NpgsqlConnection Connection { get; }

    public NpgsqlTransaction Transaction { get; }

    /// <summary>The service's clock at the start of the pass (every batch of a pass uses the same instant).</summary>
    public DateTimeOffset Now { get; }

    public int BatchSize { get; }

    /// <summary>The most a backlog count reads (100,000: the gauge says "at least this many").</summary>
    public long BacklogCap { get; }

    /// <summary>Kept across the batches of one pass (a rule's cursor past the keys it had to leave, such as a busy run).</summary>
    public Dictionary<string, object?> PassState { get; }

    /// <summary>Counts keys a batch took under another result than the rule's own (<c>busy</c>); they count towards the batch size.</summary>
    public void Count(string result, int keys) => _counted[result] = _counted.GetValueOrDefault(result) + keys;

    internal IReadOnlyDictionary<string, int> Counted => _counted;

    /// <summary>A command on the host's connection and transaction, with positional parameters.</summary>
    public NpgsqlCommand Command(string sql, params object[] parameters)
    {
        var command = new NpgsqlCommand(sql, Connection, Transaction);
        foreach (var value in parameters)
        {
            command.Parameters.Add(value as NpgsqlParameter ?? new NpgsqlParameter { Value = value });
        }

        return command;
    }

    public async Task<int> ExecuteAsync(string sql, CancellationToken ct, params object[] parameters)
    {
        await using var command = Command(sql, parameters);
        return await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<long> CountAsync(string sql, CancellationToken ct, params object[] parameters)
    {
        await using var command = Command(sql, parameters);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }
}

/// <summary>Rules every service needs (spec data-retention DR5, DR8, I12).</summary>
public static class RetentionRules
{
    /// <summary>
    /// Deletes the rows of <paramref name="table"/> whose <paramref name="column"/> is older than <paramref name="keep"/>, plus
    /// <paramref name="where"/> (plain SQL over the table's own columns, or null), by <c>ctid</c>, a batch at a time.
    /// </summary>
    public static RetentionRule DeleteOlderThan(string name, string table, string column, Func<TimeSpan> keep, string? where = null)
    {
        var quoted = SqlName.Quoted(table);
        var col = SqlName.Quoted(column);
        var filter = $"{col} < $1" + (where is null ? "" : $" AND ({where})");
        return new RetentionRule(name,
            (context, ct) => context.ExecuteAsync(
                $"""
                DELETE FROM {quoted} WHERE ctid IN (
                  SELECT ctid FROM {quoted} WHERE {filter} LIMIT $2 FOR UPDATE SKIP LOCKED)
                """, ct, (context.Now - keep()).ToUniversalTime(), context.BatchSize),
            (context, ct) => context.CountAsync(
                $"SELECT count(*) FROM (SELECT 1 FROM {quoted} WHERE {filter} LIMIT $2) AS eligible", ct,
                (context.Now - keep()).ToUniversalTime(), context.BacklogCap))
        {
            Tables = [table],
        };
    }

    /// <summary>DR5: a consumer's processed-event rows older than <c>Retention:ProcessedKeep</c> (the watermark guards past them).</summary>
    public static RetentionRule ProcessedEvents(string table, Func<TimeSpan> keep) =>
        DeleteOlderThan("processed_events", table, "processed_at", keep);
}
