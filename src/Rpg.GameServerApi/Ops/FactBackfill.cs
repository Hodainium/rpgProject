using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Analytics;
using Rpg.GameServerApi.Auth;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Observability;
using Rpg.Verification;
using Rpg.Hosting.Facts;

namespace Rpg.GameServerApi.Ops;

/// <summary>Configuration section <c>Backfill</c> (spec game-analytics G12, 3.8).</summary>
public sealed class BackfillOptions
{
    public const string Section = "Backfill";

    /// <summary>False stops the background loop (tests drive <see cref="FactBackfill.StepOnceAsync"/> themselves).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Runs per batch (one transaction).</summary>
    public int BatchRuns { get; set; } = 20;

    /// <summary>The pause after each batch, and the wait while the outbox is behind.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>A batch waits while the oldest unpublished outbox row is older than this (verification goes first, F11).</summary>
    public TimeSpan MaxOutboxAge { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>A batch waits while more outbox rows than this wait to be published.</summary>
    public int MaxUnpublished { get; set; } = 2000;

    /// <summary>
    /// Added to the cutover (<c>fact_cutover.enabled_at</c>): runs started and actions received before it are sent. Added, not
    /// subtracted: during a rolling deploy an instance on the old build accepts uploads after the migration without writing
    /// facts (G12).
    /// </summary>
    public TimeSpan CutoverMargin { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How often an idle or finished job looks for a start.</summary>
    public TimeSpan IdlePoll { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Spec game-analytics G12, 3.2a, F15: the one-time, throttled backfill. <c>POST /api/v1/admin/analytics/backfill</c> sets the
/// job running; this loop, on every API instance, then writes the facts of every run started before the cutover plus its
/// margin (a Rejected one with its <c>RunRejected</c>, spec economy-split E19), <see cref="BackfillOptions.BatchRuns"/> runs per transaction, through <see cref="RunFacts.BackfillRunAsync"/> (the
/// one writer, the live ids). <b>Throttled</b>, because it goes through the relay verification shares (F11): before each batch
/// it waits while the outbox is behind, and it pauses <see cref="BackfillOptions.Interval"/> after each batch. Each batch commits
/// its facts with its progress, under the job row's lock taken with <c>SKIP LOCKED</c>: a restart resumes after the last run
/// it finished, and two instances never run the same batch. Re-running it is harmless (deterministic ids, G5).
/// </summary>
public sealed class FactBackfill(NpgsqlDataSource dataSource, MigrationRunner migrations, IOptions<BackfillOptions> options,
    TimeProvider clock, RunSummaryCache cache, ILogger<FactBackfill> logger) : BackgroundService
{
    /// <summary>What one step did.</summary>
    public enum StepResult
    {
        /// <summary>The job is idle or done.</summary>
        NotRunning,

        /// <summary>The cutover plus its margin has not passed yet, or the outbox is behind: nothing written, wait.</summary>
        Throttled,

        /// <summary>Another instance holds the job row (it is running a batch).</summary>
        Busy,

        /// <summary>A batch of runs written.</summary>
        Batch,

        /// <summary>No run left: the job is done.</summary>
        Finished,
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = options.Value.IdlePoll;
            try
            {
                var result = await StepOnceAsync(stoppingToken);
                wait = result switch
                {
                    StepResult.Batch or StepResult.Throttled or StepResult.Busy => options.Value.Interval,
                    StepResult.Finished => TimeSpan.Zero,
                    _ => options.Value.IdlePoll,
                };
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("The fact backfill step failed ({Message}); retrying", ex.Message);
            }

            try
            {
                await Task.Delay(wait, clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>One step of the job: the throttle check, then at most one batch (tests call it directly).</summary>
    public async Task<StepResult> StepOnceAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        if (await ReadStateAsync(connection, ct) != BackfillStates.Running)
        {
            return StepResult.NotRunning;
        }

        // The margin covers old-build instances still accepting uploads without facts (G12): until it has passed, the
        // backfill would miss what they accept, so it waits as when throttled.
        var behind = clock.GetUtcNow() < await CutoffAsync(connection, null, ct) || await OutboxBehindAsync(connection, ct);
        await SetPausedAsync(connection, behind, ct);
        if (behind)
        {
            return StepResult.Throttled;
        }

        using var factTally = FactTally.Begin();
        await using var transaction = await connection.BeginTransactionAsync(ct);
        Guid? last;
        await using (var claim = new NpgsqlCommand(
                         "SELECT last_run_id FROM fact_backfill WHERE id = 1 AND state = 'running' FOR UPDATE SKIP LOCKED",
                         connection, transaction))
        {
            await using var reader = await claim.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return StepResult.Busy;   // another instance's batch, or stopped meanwhile
            }

            last = reader.IsDBNull(0) ? null : reader.GetGuid(0);
        }

        var cutoff = await CutoffAsync(connection, transaction, ct);
        var runs = new List<Guid>();
        await using (var select = new NpgsqlCommand(
                         """
                         SELECT run_id FROM runs
                         WHERE started_at < $1 AND ($2::uuid IS NULL OR run_id > $2)
                         ORDER BY run_id LIMIT $3
                         """, connection, transaction))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = cutoff.UtcDateTime });
            select.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = (object?)last ?? DBNull.Value });
            select.Parameters.Add(new NpgsqlParameter { Value = options.Value.BatchRuns });
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                runs.Add(reader.GetGuid(0));
            }
        }

        if (runs.Count == 0)
        {
            await using var done = new NpgsqlCommand(
                "UPDATE fact_backfill SET state = 'done', paused = false, finished_at = now() WHERE id = 1", connection, transaction);
            await done.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
            factTally.Commit();   // the fact counters, now the transaction committed
            logger.LogInformation("The fact backfill is done");
            return StepResult.Finished;
        }

        var now = clock.GetUtcNow();
        var rows = 0;
        foreach (var run in runs)
        {
            rows += await RunFacts.BackfillRunAsync(connection, transaction, run, cutoff, now, ct);
        }

        await using (var progress = new NpgsqlCommand(
                         """
                         UPDATE fact_backfill SET last_run_id = $1, runs_done = runs_done + $2, rows_written = rows_written + $3
                         WHERE id = 1
                         """, connection, transaction))
        {
            progress.Parameters.Add(new NpgsqlParameter { Value = runs[^1] });
            progress.Parameters.Add(new NpgsqlParameter { Value = (long)runs.Count });
            progress.Parameters.Add(new NpgsqlParameter { Value = (long)rows });
            await progress.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        factTally.Commit();   // the fact counters, now the transaction committed
        // Spec run-completion 3.2: the backfill can set an old run's final_fact; its cached summary must not keep a stale Final.
        await cache.InvalidateAsync([.. runs.Select(RunSummaryCache.SummaryKey)]);
        logger.LogInformation("Backfilled {Runs} runs ({Rows} outbox rows), up to run {RunId}", runs.Count, rows, runs[^1]);
        return StepResult.Batch;
    }

    /// <summary>
    /// <c>POST</c>: starts the job, or resumes it after a restart (running: no change). A finished job is never started again
    /// (spec data-retention DR4: the outbox deletes a row once sent, so a rerun could no longer skip the facts already sent by
    /// their ids and would send them all again; the forced rerun is gone). Returns the status and whether it is running.
    /// </summary>
    public async Task<(BackfillStatus Status, bool Started)> StartJobAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        if ((await StatusAsync(connection, ct)).State == BackfillStates.Done)
        {
            return (await StatusAsync(connection, ct), false);
        }

        await using (var start = new NpgsqlCommand(
                         """
                         UPDATE fact_backfill SET state = 'running', paused = false,
                           last_run_id = CASE WHEN state = 'done' THEN NULL ELSE last_run_id END,
                           runs_done = CASE WHEN state = 'done' THEN 0 ELSE runs_done END,
                           rows_written = CASE WHEN state = 'done' THEN 0 ELSE rows_written END,
                           started_at = CASE WHEN state = 'running' THEN started_at ELSE now() END,
                           finished_at = NULL
                         WHERE id = 1
                         """, connection))
        {
            await start.ExecuteNonQueryAsync(ct);
        }

        logger.LogInformation("The fact backfill was started");
        return (await StatusAsync(connection, ct), true);
    }

    /// <summary><c>GET</c>: the job's progress.</summary>
    public async Task<BackfillStatus> StatusAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await StatusAsync(connection, ct);
    }

    private async Task<BackfillStatus> StatusAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var cutoff = await CutoffAsync(connection, null, ct);
        await using var select = new NpgsqlCommand(
            "SELECT state, last_run_id, runs_done, rows_written, paused, started_at, finished_at FROM fact_backfill WHERE id = 1",
            connection);
        await using var reader = await select.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new BackfillStatus(reader.GetString(0), cutoff, reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetInt64(2),
            reader.GetInt64(3), reader.GetBoolean(4), Time(reader, 5), Time(reader, 6));

        static DateTimeOffset? Time(NpgsqlDataReader reader, int i) =>
            reader.IsDBNull(i) ? null : reader.GetFieldValue<DateTimeOffset>(i);
    }

    /// <summary>The cutover plus its margin (G12): runs started and actions received before it are sent.</summary>
    private async Task<DateTimeOffset> CutoffAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        CancellationToken ct)
    {
        await using var select = new NpgsqlCommand("SELECT enabled_at FROM fact_cutover WHERE id = 1", connection, transaction);
        var enabledAt = (DateTime)(await select.ExecuteScalarAsync(ct))!;
        return new DateTimeOffset(enabledAt, TimeSpan.Zero) + options.Value.CutoverMargin;
    }

    private static async Task<string> ReadStateAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand("SELECT state FROM fact_backfill WHERE id = 1", connection);
        return (string)(await select.ExecuteScalarAsync(ct))!;
    }

    /// <summary>The throttle (G12): the oldest unpublished row is too old, or too many rows wait.</summary>
    private async Task<bool> OutboxBehindAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand(
            """
            SELECT (SELECT created_at FROM outbox WHERE published_at IS NULL AND dead_lettered_at IS NULL ORDER BY seq LIMIT 1),
                   (SELECT count(*) FROM (SELECT 1 FROM outbox WHERE published_at IS NULL AND dead_lettered_at IS NULL LIMIT $1) w)
            """, connection);
        select.Parameters.Add(new NpgsqlParameter { Value = options.Value.MaxUnpublished + 1 });
        await using var reader = await select.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var oldest = reader.IsDBNull(0) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(0);
        var waiting = reader.GetInt64(1);
        return waiting > options.Value.MaxUnpublished
               || (oldest is { } at && clock.GetUtcNow() - at > options.Value.MaxOutboxAge);
    }

    private static async Task SetPausedAsync(NpgsqlConnection connection, bool paused, CancellationToken ct)
    {
        await using var update = new NpgsqlCommand(
            "UPDATE fact_backfill SET paused = $1 WHERE id = (SELECT id FROM fact_backfill WHERE id = 1 AND state = 'running' AND paused <> $1 FOR UPDATE SKIP LOCKED)", connection);
        update.Parameters.Add(new NpgsqlParameter { Value = paused });
        await update.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>
/// Spec game-analytics G12, 2.5: <c>POST /api/v1/admin/analytics/backfill</c> starts (or resumes) the backfill and
/// <c>GET</c> on the same path reports its progress; both need <c>ops-admin</c>.
/// </summary>
public static class BackfillEndpoints
{
    public const string Route = "/api/v1/admin/analytics/backfill";

    public static void MapBackfillEndpoints(this WebApplication app)
    {
        // 202 started or running; 409 with the status when it already finished. ?force=true is refused (400, nothing started):
        // spec data-retention DR4, a forced rerun would send every fact again.
        app.MapPost(Route, async (HttpContext context, bool? force, FactBackfill backfill, RpgMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return RedriveEndpoints.Forbidden(metrics);
            }

            if (force == true)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Forced rerun removed",
                    detail: "The backfill can no longer be forced to run again: sent outbox rows are deleted (spec data-retention "
                        + "DR4), so a rerun would send every fact again, and consumers past their 7-day receipts would apply them twice.");
            }

            var (status, started) = await backfill.StartJobAsync(ct);
            return started ? Results.Accepted(Route, status) : Results.Conflict(status);
        }).RequireAuthorization();

        app.MapGet(Route, async (HttpContext context, FactBackfill backfill, RpgMetrics metrics, CancellationToken ct) =>
            context.User.IsOpsAdmin()
                ? Results.Ok(await backfill.StatusAsync(ct))
                : RedriveEndpoints.Forbidden(metrics)).RequireAuthorization();
    }
}
