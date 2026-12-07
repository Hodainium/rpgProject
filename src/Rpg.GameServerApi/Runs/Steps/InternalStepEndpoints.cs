using Npgsql;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Internal;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Observability;
using Rpg.Hosting.Auth;

namespace Rpg.GameServerApi.Runs.Steps;

/// <summary>
/// Runs' internal endpoints for the verifier pool (spec economy-split E4, E11): service to service, never the game client's.
/// They need a token with the <c>runs-internal</c> realm role (Keycloak client credentials, client <c>rpg-verifier</c>); a
/// player's token is refused 403.
/// <list type="bullet">
/// <item><c>GET /internal/v1/runs/{runId}/steps/{epoch}/{stepNo}/input?gen=</c> (the job's requeue generation): 200 the step's <c>StepRequest</c> (exactly as Runs
/// built it, so the replay reads what it read when the worker built it), 425 not ready (step 1 before the genesis snapshot),
/// 409 <c>StepInputConflict</c> (decided, voided, dead-lettered, or a job older than the step's last redrive), 404 unknown (with a <c>StepInputConflict</c> body, so the
/// worker can tell it from a route that does not exist).</item>
/// <item><c>GET /internal/v1/runs/{runId}</c> (spec economy-split E8, Economy's orphan check of a run lock, client <c>rpg-economy</c>):
/// 200 <c>RunStatusResponse</c>, 404 a problem whose <c>runId</c> names the run asked about (so Economy can tell Runs' "no such
/// run" from a route that does not exist, which must never drop a lock).</item>
/// </list>
/// </summary>
public static class InternalStepEndpoints
{
    /// <summary>425 Too Early (RFC 8470): ASP.NET Core names no constant for it.</summary>
    public const int TooEarly = 425;

    public static void MapInternalStepEndpoints(this WebApplication app)
    {
        app.MapGet("/internal/v1/runs/{runId:guid}/steps/{epoch:int}/{stepNo:int}/input", async (HttpContext context, Guid runId,
            int epoch, int stepNo, int? gen, StepInputs inputs, RpgMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsRunsInternal())
            {
                metrics.AuthForbidden(PlayerAuth.RunsInternalRole);
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Service role required",
                    detail: "This endpoint needs the runs-internal role.",
                    extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.RunsInternalRequired });
            }

            return await inputs.GetAsync(runId, epoch, stepNo, ct, gen ?? 0) switch
            {
                StepInputOutcome.Ready ready => Results.Text(ready.RequestJson, "application/json", System.Text.Encoding.UTF8),
                StepInputOutcome.NotReady => Results.StatusCode(TooEarly),
                StepInputOutcome.Gone gone => Results.Json(gone.Conflict, statusCode: StatusCodes.Status409Conflict),
                _ => Results.Json(new StepInputConflict("Unknown", StepInputReasons.UnknownStep),
                    statusCode: StatusCodes.Status404NotFound),
            };
        }).RequireAuthorization();

        app.MapGet("/internal/v1/runs/{runId:guid}", async (HttpContext context, Guid runId, NpgsqlDataSource data,
            MigrationRunner migrations, RpgMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsRunsStatusReader())
            {
                // Its own role (review, 4a): Economy reads run status, never step inputs; the verifier the other way round.
                metrics.AuthForbidden(PlayerAuth.RunsStatusRole);
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Service role required",
                    detail: "This endpoint needs the runs-status role.",
                    extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.RunsInternalRequired });
            }

            await migrations.EnsureMigratedAsync(ct);
            await using var command = data.CreateCommand(
                "SELECT player_id, status, started_at, ended_at FROM runs WHERE run_id = $1");
            command.Parameters.Add(new NpgsqlParameter { Value = runId });
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Run not found",
                    detail: "Runs has no run with this id.",
                    extensions: new Dictionary<string, object?> { ["runId"] = runId });
            }

            return Results.Ok(new RunStatusResponse(runId, reader.GetGuid(0), Enum.Parse<RunStatus>(reader.GetString(1)),
                reader.GetFieldValue<DateTimeOffset>(2), reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3)));
        }).RequireAuthorization();
    }
}
