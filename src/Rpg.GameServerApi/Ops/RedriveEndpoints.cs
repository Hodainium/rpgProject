using Npgsql;
using Rpg.Contracts.Api.V1;
using Rpg.GameServerApi.Auth;
using Rpg.GameServerApi.Economy;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Observability;
using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Runs.Steps;
using Rpg.Hosting.Facts;

namespace Rpg.GameServerApi.Ops;

/// <summary>What to re-drive: one destination's outbox rows (null = both), one run's steps (null = every run).</summary>
public sealed record RedriveRequest(string? Destination = null, Guid? RunId = null);

/// <summary>How many rows went back to work.</summary>
public sealed record RedriveResponse(int Rows);

/// <summary>Which parked verification result to apply again (its message id; null = every one).</summary>
public sealed record ParkedRedriveRequest(Guid? EventId = null);

/// <summary>How many parked results were applied, and how many are still parked (they failed again).</summary>
public sealed record ParkedRedriveResponse(int Rows, int StillParked);

/// <summary>
/// The operator's way back from a dead letter (review fix 2026-11-09; specs settlement-outbox 9.5 and run-verify F8, F24).
/// Both need the <c>ops-admin</c> role (a Keycloak realm role, spec player-auth A8).
/// <list type="bullet">
/// <item><c>POST /api/v1/admin/outbox/redrive</c>: every dead-lettered, unpublished outbox row (of one destination) is
/// leasable again with its attempts at zero (a permanent failure fixed by hand). Only <c>kafka</c> exists (spec kafka-jobs); a
/// RabbitMQ step job dead-lettered before the switch comes back as a Kafka row (a legacy battle job stays where it is) (migration 0015 allows <c>rabbit</c> only as history).
/// Order still holds: the relay never leases a row while an earlier row of its key is unpublished.</item>
/// <item><c>POST /api/v1/admin/steps/redrive</c>: every dead-lettered step that is still Pending in its run's current
/// epoch (of one run) loses its dead letter, its attempts go to zero and a fresh job is written to the outbox, in one
/// transaction under the run row lock. A step of a voided epoch or an ended run is never re-driven.</item>
/// <item><c>POST /api/v1/admin/verdicts/redrive</c> (spec economy-split E5, F20): the results Runs' verdict consumer parked
/// (<c>parked_verdicts</c>) are applied again through the shared host's redrive, each in its own transaction; one that
/// fails again stays parked. A result for a step decided since is a counted duplicate.</item>
/// <item><c>POST /api/v1/admin/economy-runs/redrive</c> (spec economy-split E3, F20): the run facts the payout consumer parked
/// (<c>economy_parked_events</c>) are paid again the same way; a fact paid since is a duplicate (its event id).</item>
/// </list>
/// </summary>
public static class RedriveEndpoints
{
    public static void MapRedriveEndpoints(this WebApplication app)
    {
        app.MapPost("/api/v1/admin/outbox/redrive", async (HttpContext context, RedriveRequest? request,
            NpgsqlDataSource data, MigrationRunner migrations, RpgMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return Forbidden(metrics);
            }

            if (request?.Destination is { } destination && destination is not OutboxDestination.Kafka)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Unknown destination",
                    detail: "destination is kafka or absent.");
            }

            await migrations.EnsureMigratedAsync(ct);
            await using var command = data.CreateCommand(
                """
                UPDATE outbox SET dead_lettered_at = NULL, dead_letter_reason = NULL, attempts = 0, leased_until = NULL,
                  lease_token = NULL, destination = 'kafka',
                  topic = CASE WHEN destination = 'rabbit' AND topic = 'segment' THEN 'verify.steps' ELSE topic END
                WHERE published_at IS NULL AND dead_lettered_at IS NOT NULL
                  AND ($1::text IS NULL OR $1 = 'kafka')   -- the only destination the endpoint accepts
                  AND (destination = 'kafka' OR (destination = 'rabbit' AND topic = 'segment'))
                """);
            command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = (object?)request?.Destination ?? DBNull.Value });
            var rows = await command.ExecuteNonQueryAsync(ct);
            metrics.Redriven("outbox", rows);
            return Results.Ok(new RedriveResponse(rows));
        }).RequireAuthorization();

        app.MapPost("/api/v1/admin/steps/redrive", async (HttpContext context, RedriveRequest? request,
            NpgsqlDataSource data, MigrationRunner migrations, RpgMetrics metrics, TimeProvider clock, CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return Forbidden(metrics);
            }

            await migrations.EnsureMigratedAsync(ct);
            await using var connection = await data.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            var steps = new List<(Guid RunId, int Epoch, int StepNo, string Ruleset)>();
            await using (var select = new NpgsqlCommand(
                """
                SELECT s.run_id, s.epoch, s.step_no, r.ruleset_version
                FROM run_steps s JOIN runs r ON r.run_id = s.run_id
                WHERE s.status = 'Pending' AND s.dead_lettered_at IS NOT NULL AND s.epoch = r.epoch
                  AND r.status IN ('Active', 'Verifying') AND ($1::uuid IS NULL OR s.run_id = $1)
                ORDER BY s.run_id, s.step_no
                FOR UPDATE OF r, s
                """, connection, transaction))
            {
                select.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = (object?)request?.RunId ?? DBNull.Value });
                await using var reader = await select.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    steps.Add((reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3)));
                }
            }

            var now = clock.GetUtcNow();
            foreach (var step in steps)
            {
                // Spec economy-split 2.1: a redrive starts a new requeue generation. A dead-letter result of the old one that
                // arrives later (a copy of the job still in a retry tier) is then stale and cannot re-mark the step.
                int gen;
                await using (var update = new NpgsqlCommand(
                    """
                    UPDATE run_steps SET dead_lettered_at = NULL, dead_letter_reason = NULL, attempts = 0, requeued_at = $4,
                                         requeue_gen = requeue_gen + 1
                    WHERE run_id = $1 AND epoch = $2 AND step_no = $3
                    RETURNING requeue_gen
                    """, connection, transaction))
                {
                    update.Parameters.Add(new NpgsqlParameter { Value = step.RunId });
                    update.Parameters.Add(new NpgsqlParameter { Value = step.Epoch });
                    update.Parameters.Add(new NpgsqlParameter { Value = step.StepNo });
                    update.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
                    gen = (int)(await update.ExecuteScalarAsync(ct))!;
                }

                await RunStore.InsertStepJobAsync(connection, transaction, step.RunId, step.Epoch, step.StepNo, step.Ruleset, now, ct,
                    gen);
            }

            await transaction.CommitAsync(ct);
            metrics.Redriven("steps", steps.Count);
            return Results.Ok(new RedriveResponse(steps.Count));
        }).RequireAuthorization();

        app.MapPost("/api/v1/admin/verdicts/redrive", async (HttpContext context, ParkedRedriveRequest? request,
            FactRedrive<VerdictConsumer> redrive, MigrationRunner migrations, RpgMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return Forbidden(metrics);
            }

            await migrations.EnsureMigratedAsync(ct);
            var result = await redrive.RunAsync(request?.EventId, ct);
            metrics.Redriven("verdicts", result.Redriven);
            return Results.Ok(new ParkedRedriveResponse(result.Redriven, result.StillParked));
        }).RequireAuthorization();

        app.MapPost("/api/v1/admin/economy-runs/redrive", async (HttpContext context, ParkedRedriveRequest? request,
            FactRedrive<RunPayouts> redrive, MigrationRunner migrations, RpgMetrics metrics,
            Microsoft.Extensions.Options.IOptions<SettlementOptions> settlement,
            Microsoft.Extensions.Options.IOptions<EconomyRunsOptions> economyRuns, CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return Forbidden(metrics);
            }

            if (!EconomyRunsOptions.Runs(economyRuns.Value, settlement.Value))
            {
                // Settlement switched off pauses every payout (user 2026-12-07); a redrive would pay past the pause.
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Payouts are paused",
                    detail: "Settlement:Enabled or EconomyRuns:Enabled is false: the payout consumer is off, so parked facts are not redriven either.");
            }

            await migrations.EnsureMigratedAsync(ct);
            var result = await redrive.RunAsync(request?.EventId, ct);
            metrics.Redriven("economy_runs", result.Redriven);
            return Results.Ok(new ParkedRedriveResponse(result.Redriven, result.StillParked));
        }).RequireAuthorization();
    }

    internal static IResult Forbidden(RpgMetrics metrics)
    {
        metrics.AuthForbidden(PlayerAuth.OpsAdminRole);   // spec player-auth 5
        return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Ops admin required",
            detail: "This endpoint needs the ops-admin role.",
            extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.AdminRequired });
    }
}
