using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rpg.Contracts.Serialization;

namespace Rpg.EconomyApi;

/// <summary>What the copy found wrong, or did.</summary>
public sealed class CopyRefusedException(string message) : Exception(message);

/// <summary>The copy's report: rows per table and the checked sums, as stored in <c>economy_cutover.source_counts</c>.</summary>
public sealed record CopyReport(IReadOnlyDictionary<string, long> Rows, long Gems, long Dust, long LedgerDelta, int RunLocks);

/// <summary>
/// Spec economy-split E12, 2.6: the one-time copy of the economy tables from the Runs database into Economy's, run at the cutover
/// with the API and the workers stopped and before Economy itself first starts (<c>Rpg.EconomyApi --copy-from</c> with
/// <c>ConnectionStrings__CopySource</c> set, or the connection inline). Expand, copy, contract: Runs' tables stay, unread, until PR 6 drops them.
/// <list type="bullet">
/// <item>Refuses a target that is not empty (F23: run twice, or after Economy seeded its catalog), and a source with parked run
/// facts (<c>economy_parked_events</c>: redrive or resolve them first, so no fact is lost between the two consumers).</item>
/// <item>Copies section 3.5's tables in one target transaction from one source snapshot (repeatable read): <c>players</c> become
/// <c>accounts</c>, ledger rows still <c>pending</c> are left out (E3: 0021 voided them; their battles are paid by their facts),
/// and <c>economy_processed_events</c> comes along, so no paid fact is paid again in Economy (F5).</item>
/// <item>Writes a <c>run_locks</c> row for every Active or Verifying run (its start as the lock time, its pool, the start seen).</item>
/// <item>Checks the row counts and the sums of <c>wallets.gems</c>, <c>wallets.dust</c> and <c>wallet_ledger.delta</c>, and records
/// them in <c>economy_cutover</c>; any difference rolls the whole copy back.</item>
/// </list>
/// </summary>
public static class CopyCommand
{
    public const string Argument = "--copy-from";

    /// <summary>The command line asks for the copy: <c>--copy-from</c>, alone or with a value (<c>--copy-from=&lt;connection&gt;</c> too).</summary>
    public static bool Requested(string[] args) =>
        args.Any(a => a == Argument || a.StartsWith(Argument + "=", StringComparison.Ordinal));

    /// <summary>Where the source connection string can come from instead of the command line (which other users can list).</summary>
    public const string SourceSetting = "ConnectionStrings:CopySource";

    /// <summary>
    /// The source connection string when the command line asks for the copy: <c>--copy-from</c> alone reads
    /// <see cref="SourceSetting"/> (e.g. the environment variable <c>ConnectionStrings__CopySource</c>, so the password is not on the
    /// command line); <c>--copy-from "&lt;connection&gt;"</c> takes it inline.
    /// </summary>
    public static string? SourceFrom(string[] args, IConfiguration configuration)
    {
        if (!Requested(args))
        {
            return null;
        }

        var at = Array.IndexOf(args, Argument);
        var inline = at < 0
            ? args.First(a => a.StartsWith(Argument + "=", StringComparison.Ordinal))[(Argument.Length + 1)..]   // --copy-from=<conn>
            : at + 1 < args.Length && !args[at + 1].StartsWith("--", StringComparison.Ordinal) ? args[at + 1] : null;
        var source = string.IsNullOrWhiteSpace(inline) ? configuration[SourceSetting] : inline;
        return !string.IsNullOrWhiteSpace(source)
            ? source
            : throw new CopyRefusedException($"{Argument} needs the Runs database's connection string ({SourceSetting}, or inline).");
    }

    /// <summary>The tables copied as they are, in foreign-key order, with an optional filter on the source.</summary>
    private static readonly (string Table, string? Where)[] Tables =
    [
        ("catalog_versions", null), ("cards", null), ("card_rates", null), ("pack_types", null), ("reward_rules", null),
        ("reward_cycle_resets", null), ("wallets", null), ("wallet_ledger", "status <> 'pending'"), ("completion_marks", null),
        ("card_holdings", null), ("card_ledger", null), ("pack_pity", null), ("pack_openings", null), ("pack_inventory", null),
        ("pack_ledger", null), ("account_requests", null), ("economy_processed_events", null),
    ];

    private static readonly string[] Identities = ["wallet_ledger", "card_ledger", "pack_ledger", "reward_rules", "reward_cycle_resets"];

    /// <summary>The target tables that must be empty before the copy.</summary>
    private static readonly string[] MustBeEmpty =
        ["accounts", "economy_cutover", "cards", "reward_rules", "wallets", "card_rates", "pack_types", "run_locks"];

    public static async Task<CopyReport> RunAsync(string sourceConnection, NpgsqlDataSource target, EconomyMigrations migrations,
        TimeProvider clock, ILogger logger, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var source = new NpgsqlConnection(sourceConnection);
        await source.OpenAsync(ct);
        await using var read = await source.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await Exec(source, read, "SET TRANSACTION READ ONLY", ct);

        await using var connection = await target.OpenConnectionAsync(ct);
        await using var write = await connection.BeginTransactionAsync(ct);
        await Exec(connection, write, "LOCK TABLE accounts, economy_cutover IN EXCLUSIVE MODE", ct);
        foreach (var table in MustBeEmpty)
        {
            if (await ScalarAsync<bool>(connection, write, $"SELECT EXISTS (SELECT 1 FROM {table})", ct))
            {
                throw new CopyRefusedException($"Economy's database is not empty ({table} has rows): the copy runs once, before Economy first starts.");
            }
        }

        var parked = await ScalarAsync<long>(source, read, "SELECT count(*) FROM economy_parked_events", ct);
        if (parked > 0)
        {
            throw new CopyRefusedException($"The Runs database has {parked} parked run fact(s) (economy_parked_events): redrive or resolve them first.");
        }

        var rows = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["accounts"] = await CopyAsync(source, connection,
                "SELECT player_id, display_name, account_session, created_at FROM players",
                "accounts (player_id, display_name, account_session, created_at)", ct),
        };

        foreach (var (table, where) in Tables)
        {
            var columns = string.Join(", ", await ColumnsAsync(connection, write, table, ct));
            rows[table] = await CopyAsync(source, connection,
                $"SELECT {columns} FROM {table}" + (where is null ? "" : $" WHERE {where}"), $"{table} ({columns})", ct);
        }

        // E8: the runs in progress hold their players' cards from their start; their start is seen (they exist).
        var locks = (int)await CopyAsync(source, connection,
            """
            SELECT player_id, run_id, started_at, started_at, unlocked_characters, card_pool,
                   to_jsonb(ARRAY(SELECT c FROM unnest(character_ids) AS c ORDER BY c COLLATE "C"))
            FROM runs WHERE status IN ('Active', 'Verifying')
            """, "run_locks (player_id, run_id, locked_at, started_seen_at, unlocked_characters, card_pool, party)", ct);

        foreach (var table in Identities)
        {
            await Exec(connection, write,
                $"SELECT setval(pg_get_serial_sequence('{table}', 'id'), COALESCE((SELECT max(id) FROM {table}), 0) + 1, false)", ct);
        }

        // The checks: every table's rows, and the money.
        var expected = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["accounts"] = await ScalarAsync<long>(source, read, "SELECT count(*) FROM players", ct),
        };
        foreach (var (table, where) in Tables)
        {
            expected[table] = await ScalarAsync<long>(source, read, $"SELECT count(*) FROM {table}" + (where is null ? "" : $" WHERE {where}"), ct);
        }

        foreach (var (table, count) in expected)
        {
            var copied = await ScalarAsync<long>(connection, write, $"SELECT count(*) FROM {table}", ct);
            if (copied != count || rows[table] != count)
            {
                throw new CopyRefusedException($"{table}: {count} rows in Runs, {copied} copied. Nothing was written.");
            }
        }

        const string Money = "SELECT COALESCE(sum(gems), 0)::bigint, COALESCE(sum(dust), 0)::bigint FROM wallets";
        const string Ledger = "SELECT COALESCE(sum(delta), 0)::bigint FROM wallet_ledger WHERE status <> 'pending'";
        var (gems, dust) = await PairAsync(source, read, Money, ct);
        var ledger = await ScalarAsync<long>(source, read, Ledger, ct);
        if ((gems, dust) != await PairAsync(connection, write, Money, ct) || ledger != await ScalarAsync<long>(connection, write, Ledger, ct))
        {
            throw new CopyRefusedException("The copied wallets or ledger do not sum to the source's. Nothing was written.");
        }

        var report = new CopyReport(rows, gems, dust, ledger, locks);
        await using (var cutover = new NpgsqlCommand(
            "INSERT INTO economy_cutover (id, copied_at, source_counts) VALUES (1, $1, $2)", connection, write))
        {
            cutover.Parameters.Add(new NpgsqlParameter { Value = clock.GetUtcNow().ToUniversalTime() });
            cutover.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Jsonb, Value = JsonSerializer.Serialize(report, RpgJson.Options),
            });
            await cutover.ExecuteNonQueryAsync(ct);
        }

        await write.CommitAsync(ct);
        await read.CommitAsync(ct);
        logger.LogInformation("Economy copied from Runs: {Rows} rows in {Tables} tables, {Gems} gems, {Dust} dust, {Locks} run locks",
            rows.Values.Sum(), rows.Count, gems, dust, locks);
        return report;
    }

    /// <summary>Streams one query's rows into a target table (text COPY both ways: the column types are the same).</summary>
    /// <remarks>COPY runs inside each connection's open transaction (the source's snapshot, the target's one commit).</remarks>
    private static async Task<long> CopyAsync(NpgsqlConnection source, NpgsqlConnection target, string select, string into,
        CancellationToken ct)
    {
        long lines = 0;
        using (var reader = await source.BeginTextExportAsync($"COPY ({select}) TO STDOUT", ct))
        await using (var writer = await target.BeginTextImportAsync($"COPY {into} FROM STDIN", ct))
        {
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                await writer.WriteLineAsync(line);
                lines++;
            }
        }

        return lines;
    }

    private static async Task<List<string>> ColumnsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string table,
        CancellationToken ct)
    {
        var columns = new List<string>();
        await using var command = new NpgsqlCommand(
            "SELECT column_name FROM information_schema.columns WHERE table_schema = 'public' AND table_name = $1 ORDER BY ordinal_position",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = table });
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            columns.Add('"' + reader.GetString(0) + '"');
        }

        return columns;
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return (T)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task<(long, long)> PairAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task Exec(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(ct);
    }
}
