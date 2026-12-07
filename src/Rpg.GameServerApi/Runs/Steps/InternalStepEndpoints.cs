using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Internal;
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
    }
}
