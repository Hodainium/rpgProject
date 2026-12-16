using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Hosting.Migrations;

namespace Rpg.Hosting.Retention;

/// <summary>A service's retention: its database, its rules (run in order) and the tables whose size it reports.</summary>
public sealed class RetentionSettings
{
    /// <summary>The <c>service</c> label (runs, economy, challenges, inbox, analytics).</summary>
    public required string Service { get; init; }

    public required NpgsqlDataSource DataSource { get; init; }

    public required EmbeddedMigrationRunner Migrations { get; init; }

    public required IReadOnlyList<RetentionRule> Rules { get; init; }

    /// <summary>The tables of spec 1.1 this service owns, for <c>rpg_db_table_bytes</c> (a fixed set: a metric label).</summary>
    public IReadOnlyList<string> MeasuredTables { get; init; } = [];
}

/// <param name="Rows">Per rule, per result, the keys a pass took (or would take, under dry run).</param>
/// <param name="Failed">The rules whose pass threw (logged; the next pass tries again).</param>
public sealed record RetentionPassReport(IReadOnlyDictionary<string, IReadOnlyDictionary<string, long>> Rows,
    IReadOnlyList<string> Failed)
{
    public long Count(string rule, string result) =>
        Rows.TryGetValue(rule, out var results) ? results.GetValueOrDefault(result) : 0;
}

/// <summary>Registration of a service's retention (spec data-retention DR11).</summary>
public static class RetentionServices
{
    /// <summary>
    /// Binds <see cref="RetentionOptions"/> (section <c>Retention</c>, validated at startup) and registers the hosted
    /// <see cref="RetentionHost"/> over <paramref name="settings"/>.
    /// </summary>
    public static IServiceCollection AddRetention(this IServiceCollection services, Func<IServiceProvider, RetentionSettings> settings)
    {
        services.AddOptions<RetentionOptions>().BindConfiguration(RetentionOptions.Section)
            .Validate(RetentionOptions.Valid, RetentionOptions.ValidMessage)
            .ValidateOnStart();
        services.AddSingleton(settings);
        services.AddSingleton<RetentionHost>();
        services.AddHostedService(sp => sp.GetRequiredService<RetentionHost>());
        return services;
    }
}

/// <summary>
/// Spec data-retention DR11, 2.1: one background job per service that runs the service's retention rules every
/// <c>Retention:Interval</c>, beside live traffic. Per rule and batch, one transaction: the rule's lease
/// (<c>pg_try_advisory_xact_lock</c> on <c>retention:&lt;rule&gt;</c>; another replica holding it skips the rule this pass,
/// <c>leased</c>, F1), then the rule's batch of at most <c>BatchSize</c> keys (or the rule's own <see cref="RetentionRule.BatchSize"/>) (<c>SKIP LOCKED</c>), then the commit. Batches repeat
/// until one comes back short or <c>PassBudget</c> is spent (F10), with <c>BatchPause</c> between them. A crash mid-batch rolls the
/// batch back; the next pass takes the same keys (F2). Then the rule's backlog gauge and last-success time are set. Under
/// <c>DryRun</c> a rule only counts (<c>would_delete</c>) and changes nothing (DR13). Every failure is logged and retried next pass:
/// nothing escapes the loop.
/// </summary>
public sealed class RetentionHost(RetentionSettings settings, IOptionsMonitor<RetentionOptions> options, TimeProvider clock,
    ILogger<RetentionHost> logger) : BackgroundService
{
    private static readonly long BacklogCap = 100_000;
    private readonly SemaphoreSlim _pass = new(1, 1);

    public RetentionSettings Settings => settings;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.CurrentValue.Enabled)
        {
            logger.LogInformation("Retention ({Service}) is off", settings.Service);
            return;
        }

        try
        {
            using var timer = new PeriodicTimer(options.CurrentValue.Interval, clock);
            do
            {
                await RunPassAsync(stoppingToken);
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping: a batch cut short rolls back.
        }
    }

    /// <summary>One pass over every rule (the loop's tick; tests call it directly). One pass at a time per process.</summary>
    public async Task<RetentionPassReport> RunPassAsync(CancellationToken ct)
    {
        await _pass.WaitAsync(ct);
        try
        {
            var o = options.CurrentValue;
            var rows = new Dictionary<string, IReadOnlyDictionary<string, long>>(StringComparer.Ordinal);
            var failed = new List<string>();
            try
            {
                await settings.Migrations.EnsureMigratedAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Retention ({Service}) skipped: the database is not ready ({Message})", settings.Service, ex.Message);
                return new RetentionPassReport(rows, [.. settings.Rules.Select(r => r.Name)]);
            }

            foreach (var rule in settings.Rules)
            {
                var counts = new Dictionary<string, long>(StringComparer.Ordinal);
                var started = Stopwatch.GetTimestamp();
                try
                {
                    await (o.DryRun ? DryRunAsync(rule, o, counts, ct) : RunRuleAsync(rule, o, counts, ct));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    failed.Add(rule.Name);
                    logger.LogWarning("Retention rule {Service}/{Rule} failed, tried again next pass: {Message}", settings.Service,
                        rule.Name, ex.Message);
                }
                finally
                {
                    RetentionMetrics.PassDuration(settings.Service, rule.Name, Stopwatch.GetElapsedTime(started));
                    rows[rule.Name] = counts;
                }
            }

            await MeasureTablesAsync(ct);
            return new RetentionPassReport(rows, failed);
        }
        finally
        {
            _pass.Release();
        }
    }

    private async Task RunRuleAsync(RetentionRule rule, RetentionOptions o, Dictionary<string, long> counts, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var batchSize = BatchSizeOf(rule, o);
        var passState = new Dictionary<string, object?>(StringComparer.Ordinal);
        var budget = Stopwatch.StartNew();
        while (true)
        {
            int taken;
            IReadOnlyDictionary<string, int> other;
            await using (var connection = await settings.DataSource.OpenConnectionAsync(ct))
            await using (var transaction = await connection.BeginTransactionAsync(ct))
            {
                if (!await LeaseAsync(connection, transaction, rule, ct))
                {
                    Add(counts, rule, RetentionResults.Leased, 1);
                    return;   // another replica runs it this pass: no success recorded here, no backlog read twice
                }

                var context = new RetentionContext(connection, transaction, now, batchSize, BacklogCap, passState);
                taken = await rule.RunBatch(context, ct);
                other = context.Counted;
                await transaction.CommitAsync(ct);
            }

            Add(counts, rule, rule.Result, taken);
            foreach (var (result, keys) in other)
            {
                Add(counts, rule, result, keys);
            }

            if (taken + other.Values.Sum() < batchSize || budget.Elapsed >= o.PassBudget)
            {
                break;
            }

            await Task.Delay(o.BatchPause, ct);
        }

        var backlog = await BacklogAsync(rule, now, o, passState, ct);
        RetentionMetrics.Backlog(settings.Service, rule.Name, backlog);
        RetentionMetrics.Success(settings.Service, rule.Name, clock.GetUtcNow());
        var done = counts.Where(c => c.Key != RetentionResults.Leased && c.Value > 0).ToList();
        if (done.Count > 0)
        {
            logger.LogInformation("Retention {Service}/{Rule}: {Counts}; {Backlog} still eligible", settings.Service, rule.Name,
                string.Join(", ", done.Select(c => $"{c.Value} {c.Key}")), backlog);
        }
    }

    /// <summary>DR13: only counts, under the lease, in a transaction that is rolled back.</summary>
    private async Task DryRunAsync(RetentionRule rule, RetentionOptions o, Dictionary<string, long> counts, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var connection = await settings.DataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        if (!await LeaseAsync(connection, transaction, rule, ct))
        {
            Add(counts, rule, RetentionResults.Leased, 1);
            return;
        }

        var context = new RetentionContext(connection, transaction, now, BatchSizeOf(rule, o), BacklogCap, new Dictionary<string, object?>());
        var would = await rule.CountBacklog(context, ct);
        await transaction.RollbackAsync(ct);
        Add(counts, rule, RetentionResults.WouldDelete, would);
        RetentionMetrics.Backlog(settings.Service, rule.Name, would);
        RetentionMetrics.Success(settings.Service, rule.Name, clock.GetUtcNow());
        logger.LogInformation("Retention {Service}/{Rule} (dry run): would touch {Count}{More}", settings.Service, rule.Name, would,
            would >= BacklogCap ? " or more" : "");
    }

    private async Task<long> BacklogAsync(RetentionRule rule, DateTimeOffset now, RetentionOptions o, Dictionary<string, object?> passState,
        CancellationToken ct)
    {
        await using var connection = await settings.DataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        var context = new RetentionContext(connection, transaction, now, BatchSizeOf(rule, o), BacklogCap, passState);
        var backlog = await rule.CountBacklog(context, ct);
        await transaction.RollbackAsync(ct);
        return backlog;
    }

    /// <summary>The rule's own batch size when it has one (a heavy key, such as a whole run), else <c>Retention:BatchSize</c>.</summary>
    private static int BatchSizeOf(RetentionRule rule, RetentionOptions o) =>
        rule.BatchSize?.Invoke() is { } own && own >= 1 ? own : o.BatchSize;

    /// <summary>F1: one replica per rule at a time; held until the batch's transaction ends.</summary>
    private static async Task<bool> LeaseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RetentionRule rule,
        CancellationToken ct)
    {
        await using var lease = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
        lease.Parameters.Add(new NpgsqlParameter { Value = "retention:" + SqlName.Checked(rule.Name) });
        return await lease.ExecuteScalarAsync(ct) is true;
    }

    private void Add(Dictionary<string, long> counts, RetentionRule rule, string result, long keys)
    {
        if (keys <= 0)
        {
            return;
        }

        counts[result] = counts.GetValueOrDefault(result) + keys;
        RetentionMetrics.Rows(settings.Service, rule.Name, result, keys);
    }

    /// <summary>Spec 5: <c>rpg_db_table_bytes</c> for the service's tables of 1.1. Best effort.</summary>
    private async Task MeasureTablesAsync(CancellationToken ct)
    {
        if (settings.MeasuredTables.Count == 0)
        {
            return;
        }

        try
        {
            await using var command = settings.DataSource.CreateCommand(
                "SELECT t, COALESCE(pg_total_relation_size(to_regclass(t)), 0) FROM unnest($1::text[]) AS t");
            command.Parameters.Add(new NpgsqlParameter { Value = settings.MeasuredTables.Select(SqlName.Checked).ToArray() });
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                RetentionMetrics.TableSize(settings.Service, reader.GetString(0), reader.GetInt64(1));
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug("Table sizes not read: {Message}", ex.Message);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        _pass.Dispose();
    }
}
