using Npgsql;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Runs;
using Rpg.Hosting.Facts;
using Rpg.Verification;

namespace Rpg.GameServerApi.Ops;

/// <summary>
/// Spec economy-split E19 (user 2026-12-07): the runs rejected before PR 3 got <c>final_fact = 'rejected'</c> from migration
/// 0021 but no <c>RunRejected</c> fact. This one-shot job writes it at startup, through the normal fact writer
/// (<see cref="RunFacts.RunRejectedBackfillAsync"/>: reason <c>Operator</c> when <c>rollback_reason</c> says so, else
/// <c>Replay</c>; <c>RejectedAt</c> the run's <c>ended_at</c>), so no deploy step is needed. Rejected runs in <c>run_id</c>
/// order, <see cref="BatchRuns"/> per transaction, progress in the marker row <c>final_fact_backfill</c> taken with
/// <c>FOR UPDATE SKIP LOCKED</c> (two instances never run the same batch; a restart resumes); <c>done_at</c> ends it for good.
/// Idempotent by fact id: a run rejected live since has its fact already, and its insert is skipped.
/// </summary>
public sealed class FinalFactBackfill(NpgsqlDataSource dataSource, MigrationRunner migrations, TimeProvider clock,
    RunSummaryCache cache, ILogger<FinalFactBackfill> logger) : BackgroundService
{
    public const int BatchRuns = 200;

    /// <summary>Between two batches: at most 200 fact rows a second into the shared outbox.</summary>
    public static readonly TimeSpan BatchPause = TimeSpan.FromSeconds(1);

    public enum StepResult
    {
        /// <summary>A batch was written; there may be more.</summary>
        Batch,

        /// <summary>Nothing left: the marker is set done (this step or an earlier one).</summary>
        Done,

        /// <summary>Another instance holds the marker.</summary>
        Busy,
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                switch (await StepOnceAsync(stoppingToken))
                {
                    case StepResult.Done:
                        return;
                    case StepResult.Busy:
                        await Task.Delay(TimeSpan.FromSeconds(30), clock, stoppingToken);
                        break;
                    default:
                        // The relay is shared with the step jobs (F11): a pause between batches keeps verification ahead.
                        await Task.Delay(BatchPause, clock, stoppingToken);
                        break;
                }

                failures = 0;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Postgres not ready yet, or a failed batch (rolled back, nothing counted): try again later, never give up.
                failures++;
                logger.LogWarning("The final-fact backfill failed ({Message}); retrying", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 * failures)), clock, stoppingToken);
            }
        }
    }

    /// <summary>One batch, in one transaction under the marker row's lock.</summary>
    public async Task<StepResult> StepOnceAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        using var factTally = FactTally.Begin();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        Guid? last;
        await using (var marker = new NpgsqlCommand(
                         "SELECT last_run_id, done_at IS NOT NULL FROM final_fact_backfill WHERE id = 1 FOR UPDATE SKIP LOCKED",
                         connection, transaction))
        await using (var reader = await marker.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return StepResult.Busy;
            }

            if (reader.GetBoolean(1))
            {
                return StepResult.Done;
            }

            last = reader.IsDBNull(0) ? null : reader.GetGuid(0);
        }

        var runs = new List<Guid>();
        await using (var select = new NpgsqlCommand(
                         """
                         SELECT run_id FROM runs WHERE status = 'Rejected' AND ($1::uuid IS NULL OR run_id > $1)
                         ORDER BY run_id LIMIT $2
                         """, connection, transaction))
        {
            select.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = (object?)last ?? DBNull.Value });
            select.Parameters.Add(new NpgsqlParameter { Value = BatchRuns });
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                runs.Add(reader.GetGuid(0));
            }
        }

        if (runs.Count == 0)
        {
            await using (var done = new NpgsqlCommand("UPDATE final_fact_backfill SET done_at = now() WHERE id = 1", connection,
                             transaction))
            {
                await done.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(ct);
            factTally.Commit();
            logger.LogInformation("The final-fact backfill is done");
            return StepResult.Done;
        }

        var now = clock.GetUtcNow();
        var written = 0;
        foreach (var run in runs)
        {
            written += await RunFacts.RunRejectedBackfillAsync(connection, transaction, run, now, ct) ? 1 : 0;
        }

        await using (var progress = new NpgsqlCommand(
                         "UPDATE final_fact_backfill SET last_run_id = $1, runs_done = runs_done + $2 WHERE id = 1", connection,
                         transaction))
        {
            progress.Parameters.Add(new NpgsqlParameter { Value = runs[^1] });
            progress.Parameters.Add(new NpgsqlParameter { Value = (long)runs.Count });
            await progress.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        factTally.Commit();
        // Spec run-completion 3.2: a summary read before the commit must not keep serving a stale Final.
        await cache.InvalidateAsync([.. runs.Select(RunSummaryCache.SummaryKey)]);
        logger.LogInformation("Final-fact backfill: {Runs} Rejected runs, {Written} RunRejected written, up to run {RunId}",
            runs.Count, written, runs[^1]);
        return StepResult.Batch;
    }
}
