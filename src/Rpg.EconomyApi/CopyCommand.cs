using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rpg.Contracts.Serialization;

namespace Rpg.EconomyApi;

/// <summary>What the copy found wrong, or did.</summary>
public sealed class CopyRefusedException(string message) : Exception(message);

/// <summary>The copy committed in Economy, but its marker in Runs was not written: run <c>--mark-copied</c>.</summary>
public sealed class CopyMarkerException(string message, Exception inner) : Exception(message, inner);

/// <summary>The copy's report: rows per table and the checked sums, as stored in <c>economy_cutover.source_counts</c>.</summary>
public sealed record CopyReport(IReadOnlyDictionary<string, long> Rows, long Gems, long Dust, long LedgerDelta, int RunLocks);

/// <summary>
/// Spec economy-split E12, 2.6: the one-time copy of the economy tables from the Runs database into Economy's, run at the cutover
/// with the API and the workers stopped and before Economy itself first starts (<c>Rpg.EconomyApi --copy-from</c> with
/// <c>ConnectionStrings__CopySource</c> set, or the connection inline). Expand, copy, contract: Runs' tables stayed, unread, until its migration 0023 (PR 6) dropped them; on a source past it
/// the copy is refused (there is nothing left to copy).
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

    /// <summary>
    /// Spec economy-split PR 6 (E12): confirms an earlier copy into Runs' marker without copying (a database copied at the 4b
    /// cutover, before the marker existed). Same source settings as <see cref="Argument"/>.
    /// </summary>
    public const string MarkArgument = "--mark-copied";

    /// <summary>
    /// Spec economy-split PR 6 (E12, user 2026-12-07): the operator's decision that a Runs database's economy data is thrown
    /// away, not copied (a dev or test database whose Economy was seeded fresh). Writes the marker with <c>how = discarded</c>
    /// after logging what 0023 will drop. Same source settings as <see cref="Argument"/>, plus <see cref="DiscardConfirmArgument"/>.
    /// </summary>
    public const string DiscardArgument = "--mark-discarded";

    /// <summary>The confirmation <see cref="DiscardArgument"/> requires: <c>--yes-discard &lt;the Runs database's name&gt;</c>.</summary>
    public const string DiscardConfirmArgument = "--yes-discard";

    /// <summary>
    /// <b>A one-time cutover tool's table in the Runs database</b>, created by this command, not by a Runs migration: it
    /// records that Economy holds a confirmed copy of Runs' economy tables, which Runs' migration 0023 requires before it drops
    /// them (or that an operator chose to discard them: <c>discarded</c>, no target). One row; the target is a database name,
    /// never a connection string. So the source connection must be the owner of Runs' tables (the role the API migrates
    /// with) or a member of it: it creates this table, and locks the economy tables while it writes the row (the copy's
    /// reads stay in a read-only snapshot). Any other role is refused before anything is written.
    /// </summary>
    public const string MarkerDdl =
        """
        CREATE TABLE IF NOT EXISTS economy_copy_marker (
          id int PRIMARY KEY CHECK (id = 1),
          copied_at timestamptz NOT NULL,
          marked_at timestamptz NOT NULL,
          target_database text,
          how text NOT NULL CHECK (how IN ('copy', 'mark_copied', 'discarded')),
          CHECK ((how = 'discarded') = (target_database IS NULL)))
        """;

    /// <summary>The command line asks for the copy: <c>--copy-from</c>, alone or with a value (<c>--copy-from=&lt;connection&gt;</c> too).</summary>
    public static bool Requested(string[] args, string argument = Argument) =>
        args.Any(a => a == argument || a.StartsWith(argument + "=", StringComparison.Ordinal));

    /// <summary>Where the source connection string can come from instead of the command line (which other users can list).</summary>
    public const string SourceSetting = "ConnectionStrings:CopySource";

    /// <summary>
    /// The source connection string when the command line asks for the copy: <c>--copy-from</c> alone reads
    /// <see cref="SourceSetting"/> (e.g. the environment variable <c>ConnectionStrings__CopySource</c>, so the password is not on the
    /// command line); <c>--copy-from "&lt;connection&gt;"</c> takes it inline.
    /// </summary>
    public static string? SourceFrom(string[] args, IConfiguration configuration, string argument = Argument)
    {
        if (!Requested(args, argument))
        {
            return null;
        }

        var at = Array.IndexOf(args, argument);
        var inline = at < 0
            ? args.First(a => a.StartsWith(argument + "=", StringComparison.Ordinal))[(argument.Length + 1)..]   // --copy-from=<conn>
            : at + 1 < args.Length && !args[at + 1].StartsWith("--", StringComparison.Ordinal) ? args[at + 1] : null;
        var source = string.IsNullOrWhiteSpace(inline) ? configuration[SourceSetting] : inline;
        return !string.IsNullOrWhiteSpace(source)
            ? source
            : throw new CopyRefusedException($"{argument} needs the Runs database's connection string ({SourceSetting}, or inline).");
    }

    /// <summary>The tables copied as they are, in foreign-key order, with an optional filter on the source.</summary>
    private static readonly (string Table, string? Where)[] Tables =
    [
        ("catalog_versions", null), ("cards", null), ("card_rates", null), ("pack_types", null), ("reward_rules", null),
        ("reward_cycle_resets", null), ("wallets", null), ("wallet_ledger", "status <> 'pending'"), ("completion_marks", null),
        ("card_holdings", null), ("card_ledger", null), ("pack_pity", null), ("pack_openings", null), ("pack_inventory", null),
        ("pack_ledger", null), ("account_requests", null), ("economy_processed_events", null),
    ];

    /// <summary>The money the copy checks and records (and <see cref="MarkCopiedAsync"/> checks again).</summary>
    private const string MoneySql = "SELECT COALESCE(sum(gems), 0)::bigint, COALESCE(sum(dust), 0)::bigint FROM wallets";

    private const string LedgerSql = "SELECT COALESCE(sum(delta), 0)::bigint FROM wallet_ledger WHERE status <> 'pending'";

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

        if (!await ScalarAsync<bool>(source, read, "SELECT to_regclass('wallets') IS NOT NULL", ct))
        {
            throw new CopyRefusedException(
                "The Runs database has no economy tables: its migration 0023 dropped them after the cutover, so there is nothing to copy.");
        }

        await EnsureOwnerAsync(source, read, ct);   // before anything is copied: the marker at the end needs the owner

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

        var (gems, dust) = await PairAsync(source, read, MoneySql, ct);
        var ledger = await ScalarAsync<long>(source, read, LedgerSql, ct);
        if ((gems, dust) != await PairAsync(connection, write, MoneySql, ct) || ledger != await ScalarAsync<long>(connection, write, LedgerSql, ct))
        {
            throw new CopyRefusedException("The copied wallets or ledger do not sum to the source's. Nothing was written.");
        }

        var report = new CopyReport(rows, gems, dust, ledger, locks);
        var copiedAt = clock.GetUtcNow();   // one reading: Economy's record and Runs' marker carry the same time
        await using (var cutover = new NpgsqlCommand(
            "INSERT INTO economy_cutover (id, copied_at, source_counts) VALUES (1, $1, $2)", connection, write))
        {
            cutover.Parameters.Add(new NpgsqlParameter { Value = copiedAt.ToUniversalTime() });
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

        // PR 6: Runs' 0023 drops its economy tables only once this marker says Economy has them. Written after Economy's
        // commit (two databases, no shared transaction): a failure here leaves a copy without a marker, the safe side (0023
        // refuses). The marker's transaction locks the economy tables and measures them again: a row written in Runs after the
        // snapshot (an API left running) means the copy missed it, and no marker is written.
        try
        {
            await WriteMarkerAsync(sourceConnection, target, copiedAt, clock, "copy", report, logger, ct);
        }
        catch (CopyRefusedException ex)
        {
            throw new CopyMarkerException(
                $"Economy's copy is committed, but Runs changed after its snapshot, so no marker was written ({ex.Message}). Stop "
                + "everything that writes the Runs database, reset Economy's database and copy again.", ex);
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or ArgumentException)
        {
            throw new CopyMarkerException(
                $"Economy's copy is committed, but its marker in the Runs database was not written ({ex.Message}). The source role needs "
                + $"to own Runs' tables (the role the API migrates with: see MarkerDdl); then run {MarkArgument}.", ex);
        }

        return report;
    }

    /// <summary>
    /// Spec economy-split PR 6 (E12): confirms an earlier copy without copying, for a Runs database copied before the marker
    /// existed. Reads Economy's <c>economy_cutover</c> (no row: refused) and checks the Runs database against it, in the
    /// marker's own transaction with the economy tables locked: for every copied economy table the count (with the copy's
    /// filters) must equal the copied count, and the gems, dust and ledger sums must be equal. <c>players</c> (Runs still adds
    /// players) and the run locks (derived from runs) are left out. Any difference is refused with a list of them, and
    /// nothing is written; otherwise the marker is written.
    /// </summary>
    public static async Task<CopyReport> MarkCopiedAsync(string sourceConnection, NpgsqlDataSource target, TimeProvider clock,
        ILogger logger, CancellationToken ct)
    {
        CopyReport? copied = null;
        DateTimeOffset copiedAt = default;
        if (await TableExistsAsync(target, "economy_cutover", ct))
        {
            await using var cutover = target.CreateCommand("SELECT copied_at, source_counts::text FROM economy_cutover WHERE id = 1");
            await using var reader = await cutover.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                copiedAt = reader.GetFieldValue<DateTimeOffset>(0);
                copied = JsonSerializer.Deserialize<CopyReport>(reader.GetString(1), RpgJson.Options);
            }
        }

        if (copied is null)
        {
            throw new CopyRefusedException($"Economy's database has no copy recorded (economy_cutover is empty): nothing to confirm; run {Argument}.");
        }

        await WriteMarkerAsync(sourceConnection, target, copiedAt, clock, "mark_copied", copied, logger, ct);
        return copied;
    }

    /// <summary>
    /// Spec economy-split PR 6 (E12, user 2026-12-07): the operator throws a Runs database's economy data away instead of
    /// copying it, so 0023 may drop it. Refused unless <paramref name="confirmedDatabase"/> names the Runs database (a guard
    /// against the wrong connection), when Economy records a copy (then it is <see cref="MarkArgument"/>'s), and when Runs has
    /// no economy tables. Logs every table's rows and the sums being discarded, as measured in the marker's transaction, then
    /// writes the marker (<c>how = discarded</c>, no target). Returns what is discarded (its <c>RunLocks</c> is 0).
    /// </summary>
    public static async Task<CopyReport> MarkDiscardedAsync(string sourceConnection, string? confirmedDatabase, NpgsqlDataSource target,
        TimeProvider clock, ILogger logger, CancellationToken ct)
    {
        string database;
        await using (var named = new NpgsqlConnection(sourceConnection))   // the database it really reaches, named or the default
        {
            await named.OpenAsync(ct);
            await using var current = new NpgsqlCommand("SELECT current_database()", named);
            database = (string)(await current.ExecuteScalarAsync(ct))!;
        }

        if (!string.Equals(confirmedDatabase, database, StringComparison.Ordinal))
        {
            throw new CopyRefusedException(
                $"{DiscardArgument} throws the Runs database's economy data away for good: confirm with {DiscardConfirmArgument} <its name> "
                + $"(the connection names '{database}').");
        }

        if (await TableExistsAsync(target, "economy_cutover", ct))
        {
            await using var cutover = target.CreateCommand("SELECT count(*) FROM economy_cutover");
            if ((long)(await cutover.ExecuteScalarAsync(ct))! > 0)
            {
                throw new CopyRefusedException($"Economy's database records a copy: confirm it with {MarkArgument} instead of discarding.");
            }
        }

        return await WriteMarkerAsync(sourceConnection, null, clock.GetUtcNow(), clock, "discarded", null, logger, ct);
    }

    /// <summary>
    /// The source connection's role owns Runs' tables (the role the API migrates with) or is a member of it: only that role
    /// may lock them against writers (SHARE mode needs more than SELECT), and only then is the marker it creates one the
    /// API's migration 0023 can read. Otherwise refused, before anything is written.
    /// </summary>
    private static async Task EnsureOwnerAsync(NpgsqlConnection runs, NpgsqlTransaction transaction, CancellationToken ct)
    {
        if (!await ScalarAsync<bool>(runs, transaction,
                "SELECT pg_has_role(current_user, (SELECT relowner FROM pg_class WHERE oid = to_regclass('wallets')), 'USAGE')", ct))
        {
            throw new CopyRefusedException(
                "The source connection's role does not own the Runs database's tables: connect as their owner (the role the API "
                + "migrates with), which can lock them and whose marker the API's migration 0023 can read.");
        }
    }

    /// <summary>
    /// The Runs database's economy rows as the copy counts them (each table in <paramref name="tables"/> with its filter) and
    /// the sums. A table <paramref name="tables"/> leaves out has no entry, so it differs from any copy.
    /// </summary>
    private static async Task<CopyReport> MeasureAsync(NpgsqlConnection source, NpgsqlTransaction transaction,
        IEnumerable<(string Table, string? Where)> tables, CancellationToken ct)
    {
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (table, where) in tables)
        {
            rows[table] = await ScalarAsync<long>(source, transaction, $"SELECT count(*) FROM {table}" + (where is null ? "" : $" WHERE {where}"), ct);
        }

        var (gems, dust) = await PairAsync(source, transaction, MoneySql, ct);
        return new CopyReport(rows, gems, dust, await ScalarAsync<long>(source, transaction, LedgerSql, ct), 0);
    }

    /// <summary>Every way <paramref name="now"/> differs from what was copied (each table's count, the three sums).</summary>
    private static List<string> Differences(CopyReport copied, CopyReport now)
    {
        var differences = new List<string>();
        foreach (var (table, _) in Tables)
        {
            var then = copied.Rows.TryGetValue(table, out var count) ? count : -1;
            var current = now.Rows.TryGetValue(table, out var rows) ? rows.ToString(CultureInfo.InvariantCulture) : "no table";
            if (!now.Rows.TryGetValue(table, out var have) || have != then)
            {
                differences.Add($"{table}: {then} copied, {current} in Runs now");
            }
        }

        foreach (var (name, then, current) in new[]
                 {
                     ("gems", copied.Gems, now.Gems), ("dust", copied.Dust, now.Dust), ("ledger delta", copied.LedgerDelta, now.LedgerDelta),
                 })
        {
            if (current != then)
            {
                differences.Add($"sum of {name}: {then} copied, {current} in Runs now");
            }
        }

        return differences;
    }

    /// <summary>
    /// Writes the one marker row into the Runs database (creating its table: a one-time cutover tool, see <see cref="MarkerDdl"/>),
    /// in one transaction that first locks the economy tables against writers (SHARE) and measures them: with
    /// <paramref name="copied"/>, any difference from it refuses (<see cref="CopyRefusedException"/>, nothing written); without
    /// (discarded), the measurement is what the marker lets 0023 drop, and is logged. <paramref name="target"/> null: discarded,
    /// no Economy database holds the rows. A marker already there is kept and reported, never overwritten.
    /// </summary>
    private static async Task<CopyReport> WriteMarkerAsync(string sourceConnection, NpgsqlDataSource? target, DateTimeOffset copiedAt,
        TimeProvider clock, string how, CopyReport? copied, ILogger logger, CancellationToken ct)
    {
        await using var runs = new NpgsqlConnection(sourceConnection);
        await runs.OpenAsync(ct);
        await using var transaction = await runs.BeginTransactionAsync(ct);
        if (!await ScalarAsync<bool>(runs, transaction, "SELECT to_regclass('wallets') IS NOT NULL", ct))
        {
            throw new CopyRefusedException("The Runs database has no economy tables (its migration 0023 already ran): nothing to mark.");
        }

        await EnsureOwnerAsync(runs, transaction, ct);

        // Only the tables this database has: one before Runs' 0021 (a dev database left behind) has no economy_processed_events.
        var present = new List<(string Table, string? Where)>();
        foreach (var entry in Tables)
        {
            if (await ScalarAsync<bool>(runs, transaction, $"SELECT to_regclass('{entry.Table}') IS NOT NULL", ct))
            {
                present.Add(entry);
            }
        }

        await Exec(runs, transaction, $"LOCK TABLE {string.Join(", ", present.Select(t => t.Table))} IN SHARE MODE", ct);
        var now = await MeasureAsync(runs, transaction, present, ct);
        if (copied is not null && Differences(copied, now) is { Count: > 0 } differences)
        {
            throw new CopyRefusedException(
                "The Runs database no longer matches Economy's copy, so the copy cannot be confirmed (nothing was written):"
                + Environment.NewLine + string.Join(Environment.NewLine, differences.Select(d => "  " + d)));
        }

        await Exec(runs, transaction, MarkerDdl, ct);
        int written;
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO economy_copy_marker (id, copied_at, marked_at, target_database, how) VALUES (1, $1, $2, $3, $4)
            ON CONFLICT (id) DO NOTHING
            """, runs, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = copiedAt.ToUniversalTime() });
            insert.Parameters.Add(new NpgsqlParameter { Value = clock.GetUtcNow().ToUniversalTime() });
            insert.Parameters.Add(new NpgsqlParameter<string?>
            {
                TypedValue = target is null ? null : new NpgsqlConnectionStringBuilder(target.ConnectionString).Database ?? "",
            });
            insert.Parameters.Add(new NpgsqlParameter { Value = how });
            written = await insert.ExecuteNonQueryAsync(ct);
        }

        var existing = written == 1
            ? null
            : await ScalarAsync<string>(runs, transaction,
                "SELECT how || ' (target ' || COALESCE(target_database, 'none') || ', copied ' || copied_at::text || ')' FROM economy_copy_marker", ct);
        await transaction.CommitAsync(ct);

        var database = runs.Database;
        if (existing is not null)
        {
            logger.LogWarning("The Runs database {Database} already has its marker, kept as it was: {Existing}", database, existing);
            return now;
        }

        if (copied is null)
        {
            foreach (var (table, rows) in now.Rows.Where(r => r.Value > 0))
            {
                logger.LogWarning("Discarded by the operator in {Database}: {Table} {Rows} rows", database, table, rows);
            }

            logger.LogWarning("Discarded by the operator in {Database}: {Gems} gems, {Dust} dust, ledger delta {Ledger}; marker written, "
                              + "migration 0023 drops them at the API's next start", database, now.Gems, now.Dust, now.LedgerDelta);
        }
        else
        {
            logger.LogInformation("Economy's copy of {CopiedAt:O} confirmed against the Runs database {Database} ({How}); marker written",
                copiedAt, database, how);
        }

        return now;
    }

    private static async Task<bool> TableExistsAsync(NpgsqlDataSource data, string table, CancellationToken ct)
    {
        await using var command = data.CreateCommand("SELECT to_regclass($1) IS NOT NULL");
        command.Parameters.Add(new NpgsqlParameter { Value = table });
        return (bool)(await command.ExecuteScalarAsync(ct))!;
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
