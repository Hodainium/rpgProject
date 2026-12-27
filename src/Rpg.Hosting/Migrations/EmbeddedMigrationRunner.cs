using System.Reflection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Rpg.Hosting.Migrations;

/// <summary>
/// Applies a service's embedded <c>Migrations/NNNN_name.sql</c> files in order (spec server-authority 3.4; shared since spec
/// game-analytics PR 2, so every service migrates its own database the same way). Everything runs in one transaction under
/// <c>pg_advisory_xact_lock</c>, so two instances starting together never migrate twice: the second waits, then finds nothing
/// left to do. Applied files are recorded in <c>schema_migrations</c>. A service subclasses it with its scripts and lock key.
/// </summary>
public abstract class EmbeddedMigrationRunner(NpgsqlDataSource dataSource, IReadOnlyList<(string Name, string Sql)> scripts,
    long lockKey, ILogger logger)
{
    /// <summary>A script may build an index or a materialized view over a whole history (as analytics' refresher, which allows the
    /// same); with the connection's default of 30 s one that is too slow would fail on every retry.</summary>
    private const int ScriptTimeoutSeconds = 300;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _done;

    /// <summary>Migrates once per process; later calls return at once. Throws NpgsqlException when Postgres is down.</summary>
    public async Task EnsureMigratedAsync(CancellationToken ct)
    {
        if (_done)
        {
            return;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (!_done)
            {
                await MigrateAsync(ct);
                _done = true;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task MigrateAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        // A migration says what it could not carry over with RAISE NOTICE (0014: events it skipped); it reaches the log.
        connection.Notice += (_, args) => logger.LogWarning("Migration notice: {Notice}", args.Notice.MessageText);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await Execute(connection, transaction, $"SELECT pg_advisory_xact_lock({lockKey})", ct);
        await Execute(connection, transaction,
            "CREATE TABLE IF NOT EXISTS schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL)", ct);

        var applied = new HashSet<string>();
        await using (var select = new NpgsqlCommand("SELECT name FROM schema_migrations", connection, transaction))
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                applied.Add(reader.GetString(0));
            }
        }

        foreach (var (name, sql) in scripts.Where(script => !applied.Contains(script.Name)))
        {
            await Execute(connection, transaction, sql, ct, ScriptTimeoutSeconds);
            await using var record = new NpgsqlCommand(
                "INSERT INTO schema_migrations (name, applied_at) VALUES ($1, now())", connection, transaction);
            record.Parameters.Add(new NpgsqlParameter { Value = name });
            await record.ExecuteNonQueryAsync(ct);
            logger.LogInformation("Applied migration {Migration}", name);
        }

        await transaction.CommitAsync(ct);
    }

    private static async Task Execute(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        CancellationToken ct, int? timeoutSeconds = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.CommandTimeout = timeoutSeconds ?? command.CommandTimeout;
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The scripts embedded in <paramref name="assembly"/> under <paramref name="prefix"/> as (name, sql), sorted by name.</summary>
    public static IReadOnlyList<(string Name, string Sql)> LoadScripts(Assembly assembly, string prefix) =>
        assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(name =>
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                using var reader = new StreamReader(stream);
                return (name[prefix.Length..], reader.ReadToEnd());
            })
            .ToList();
}

/// <summary>
/// A migration's deliberate refusal: <c>RAISE EXCEPTION ... USING ERRCODE = 'RPG01'</c> (a guard that must not be retried, such
/// as Runs' 0023 dropping data whose copy was never confirmed). A database that is down is never a refusal: it is retried.
/// </summary>
public static class MigrationRefusal
{
    public const string SqlState = "RPG01";

    public static bool Is(PostgresException ex) => ex.SqlState == SqlState;
}

/// <summary>
/// Migrates at startup without blocking it (the server must start while Postgres is down): retries in the
/// background until it succeeds. Requests also call <see cref="EmbeddedMigrationRunner.EnsureMigratedAsync"/> first, so the
/// first request after Postgres comes back migrates if this loop hasn't yet. A <see cref="MigrationRefusal"/> is not retried:
/// the service logs it and stops (exit code 1).
/// </summary>
public sealed class StartupMigration<TRunner>(TRunner runner, ILogger<StartupMigration<TRunner>> logger,
    IHostApplicationLifetime lifetime) : BackgroundService
    where TRunner : EmbeddedMigrationRunner
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await runner.EnsureMigratedAsync(stoppingToken);
                return;
            }
            catch (PostgresException ex) when (MigrationRefusal.Is(ex))
            {
                // A migration refused on purpose (spec economy-split PR 6, 0023's guard): retrying cannot help and serving
                // without the schema would fail every request, so the service stops and says what to do.
                logger.LogCritical("A migration refused to run: {Message} {Hint} The service stops.", ex.MessageText, ex.Hint);
                Environment.ExitCode = 1;
                lifetime.StopApplication();
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Migrations not applied ({Message}); retrying in {Interval}", ex.Message, RetryInterval);
                await Task.Delay(RetryInterval, stoppingToken);
            }
        }
    }
}
