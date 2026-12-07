using Npgsql;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Auth;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Observability;
using Rpg.GameServerApi.Runs;
using Rpg.Hosting.Facts;

namespace Rpg.GameServerApi.Ops;

/// <summary>Why the operator closes the run: free text for the log (the fact's reason is always <c>Operator</c>).</summary>
public sealed record RunRejectRequest(string? Reason = null);

/// <summary>A page of runs waiting for the operator reject; <c>Next</c> is the cursor of the next page (null: the last).</summary>
public sealed record RunsAwaitingFinalFactResponse(IReadOnlyList<RunAwaitingFinalFact> Runs, string? Next);

/// <summary>
/// Spec economy-split E19, F26: <c>POST /api/v1/admin/runs/{runId}/reject</c> (<c>ops-admin</c>). A run whose step is
/// dead-lettered for good stays undecided (no final fact); the operator closes it here. In one transaction under the run row
/// lock, the verifier's own terminal rollback (<see cref="RunAggregator.RejectByOperatorAsync"/>): the tail after the verified
/// prefix archived (actions and battles), epoch + 1, a <c>run_rollbacks</c> row and <c>rollback_reason</c> <c>Operator</c>
/// (so the client is told 1108), its steps voided (a late verdict is a counted duplicate), and its facts: <c>RunRolledBack</c>,
/// <c>RunEnded</c> (Rejected) and the final fact <c>RunRejected</c> (Operator) through the guarded <c>runs.final_fact</c>. Then
/// the run's and the archived battles' caches. 204; 409 1109 when the run has its final fact already or is verified to its end
/// (a verified run is never rejected, I3); 404 for an unknown run.
/// </summary>
public static class RunRejectEndpoints
{
    public const int DefaultListLimit = 100;
    public const int MaxListLimit = 500;

    public static void MapRunRejectEndpoints(this WebApplication app)
    {
        // Spec economy-split F26: the runs only the operator reject can close, oldest end first, paged (limit 1..500, default
        // 100; after = the previous page's Next). 400 for a limit out of range or a cursor that does not parse.
        app.MapGet("/api/v1/admin/runs/awaiting-final-fact", async (HttpContext context, int? limit, string? after,
            RunStore store, RpgMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return RedriveEndpoints.Forbidden(metrics);
            }

            var take = limit ?? DefaultListLimit;
            if (take is < 1 or > MaxListLimit)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Limit out of range",
                    detail: $"limit is 1..{MaxListLimit}");
            }

            (DateTimeOffset, Guid)? cursor = null;
            if (after is not null)
            {
                if (ParseCursor(after) is not { } parsed)
                {
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Bad cursor");
                }

                cursor = parsed;
            }

            var runs = await store.AwaitingFinalFactAsync(take, cursor, ct);
            var next = runs.Count == take ? $"{runs[^1].EndedAt.UtcTicks}.{runs[^1].RunId:N}" : null;
            return Results.Ok(new RunsAwaitingFinalFactResponse(runs, next));
        }).RequireAuthorization();

        app.MapPost("/api/v1/admin/runs/{runId:guid}/reject", async (HttpContext context, Guid runId, RunRejectRequest? request,
            NpgsqlDataSource data, MigrationRunner migrations, RunSummaryCache cache, RpgMetrics metrics, TimeProvider clock,
            ILoggerFactory logs, CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return RedriveEndpoints.Forbidden(metrics);
            }

            await migrations.EnsureMigratedAsync(ct);
            var now = clock.GetUtcNow();
            Guid playerId;
            string? finalFact;
            string status;
            int verifiedSeq, lastSeq;
            AggregateResult aggregate;
            using var factTally = FactTally.Begin();
            await using (var connection = await data.OpenConnectionAsync(ct))
            await using (var transaction = await connection.BeginTransactionAsync(ct))
            {
                await using (var select = new NpgsqlCommand(
                    "SELECT player_id, final_fact, status, verified_seq, last_seq FROM runs WHERE run_id = $1 FOR UPDATE",
                    connection, transaction))
                {
                    select.Parameters.Add(new NpgsqlParameter { Value = runId });
                    await using var reader = await select.ExecuteReaderAsync(ct);
                    if (!await reader.ReadAsync(ct))
                    {
                        return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Run not found");
                    }

                    playerId = reader.GetGuid(0);
                    finalFact = reader.IsDBNull(1) ? null : reader.GetString(1);
                    status = reader.GetString(2);
                    verifiedSeq = reader.GetInt32(3);
                    lastSeq = reader.GetInt32(4);
                }

                // A run with its final fact, or one that is verified to its end and only waits for RunVerified (a run from before
                // the fact cutover that the backfill has not reached): never rejected (I3, a verified run is never taken back).
                // The same rule as RunFacts.RunVerifiedIfCompleteAsync: a run ended before any upload is verified by its genesis step.
                var complete = status == nameof(RunStatus.Won)
                               || (status is nameof(RunStatus.Lost) or nameof(RunStatus.Abandoned) && verifiedSeq >= lastSeq
                                   && (lastSeq > 0 || await GenesisVerifiedAsync(connection, transaction, runId, ct)));
                if (finalFact is not null || complete || status == nameof(RunStatus.Rejected))
                {
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Run already final",
                        detail: $"The run is final already ({finalFact ?? status}).",
                        extensions: new Dictionary<string, object?>
                        {
                            ["errorCode"] = ApiErrors.RunAlreadyFinal, ["finalFact"] = finalFact, ["status"] = status,
                        });
                }

                // The terminal rollback the verifier would do, with its facts (RunRolledBack, RunEnded, RunRejected Operator).
                aggregate = await RunAggregator.RejectByOperatorAsync(connection, transaction, runId, now, ct);
                // A genesis step still Pending (the anchor is never part of the dropped tail) cannot be decided either.
                await Execute(connection, transaction,
                    "UPDATE run_steps SET status = 'Voided' WHERE run_id = $1 AND status = 'Pending'", ct, runId);
                await transaction.CommitAsync(ct);
                factTally.Commit();   // the fact counters, now the transaction committed
            }

            logs.CreateLogger("RunReject").LogWarning("Run {Run} rejected by operator {Operator}: {Reason}", runId,
                context.User.FindFirst("sub")?.Value, request?.Reason ?? "(no reason given)");
            metrics.RunVerdict("rejected_operator");
            await cache.InvalidateAsync([RunSummaryCache.SummaryKey(runId), RunSummaryCache.CurrentKey(playerId),
                .. Enumerable.Range(0, 40).Select(floor => RunSummaryCache.FloorKey(runId, floor))]);
            await cache.VoidBattlesAsync(runId, aggregate.VoidedBattleSeqs ?? []);
            return Results.NoContent();
        }).RequireAuthorization();
    }

    /// <summary>The list's cursor: the last run's end in UTC ticks and its id, <c>{ticks}.{runId:N}</c>.</summary>
    private static (DateTimeOffset, Guid)? ParseCursor(string cursor)
    {
        var parts = cursor.Split('.');
        return parts.Length == 2 && long.TryParse(parts[0], out var ticks) && ticks >= 0 && ticks <= DateTimeOffset.MaxValue.UtcTicks
               && Guid.TryParseExact(parts[1], "N", out var runId)
            ? (new DateTimeOffset(ticks, TimeSpan.Zero), runId)
            : null;
    }

    private static async Task<bool> GenesisVerifiedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        CancellationToken ct)
    {
        await using var genesis = new NpgsqlCommand(
            "SELECT 1 FROM run_steps WHERE run_id = $1 AND kind = 'genesis' AND status = 'Verified'", connection, transaction);
        genesis.Parameters.Add(new NpgsqlParameter { Value = runId });
        return await genesis.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task Execute(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct,
        params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(ct);
    }
}
