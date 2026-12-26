using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Economy;
using Rpg.Contracts.Internal;
using Rpg.Economy;
using Rpg.Economy.Cards;

namespace Rpg.EconomyApi;

/// <summary>Shared problem answers.</summary>
public static class EconomyResults
{
    /// <summary>Spec economy-split E9: the Retry-After of a 503 1501.</summary>
    public const string RetryAfterSeconds = "5";

    public static IResult BadRequest(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Bad request", detail: detail);

    public static IResult AdminForbidden(EconomyMetrics metrics)
    {
        metrics.AuthForbidden(PlayerAuth.EconomyAdminRole);   // spec player-auth 5
        return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Economy admin required",
            detail: "This endpoint needs the economy-admin role.",
            extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.AdminRequired });
    }

    public static IResult OpsForbidden(EconomyMetrics metrics)
    {
        metrics.AuthForbidden(PlayerAuth.OpsAdminRole);
        return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Ops admin required",
            detail: "This endpoint needs the ops-admin role.",
            extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.AdminRequired });
    }
}

/// <summary>The wallet read model (spec settlement-outbox 2.4), from Economy's database; no cache (spec read-optimization RS3).</summary>
public sealed class WalletStore(NpgsqlDataSource dataSource, EconomyMigrations migrations)
{
    public const int RecentEntries = 20;

    public async Task<WalletResponse> GetAsync(Guid playerId, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        long gems = 0;
        long version = 0;
        await using (var wallet = dataSource.CreateCommand("SELECT gems, account_version FROM wallets WHERE player_id = $1"))
        {
            wallet.Parameters.Add(new NpgsqlParameter { Value = playerId });
            await using var reader = await wallet.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                gems = reader.GetInt64(0);
                version = reader.GetInt64(1);
            }
        }

        return new WalletResponse(gems, version);
    }

    /// <summary>Spec read-optimization RS16: the player's newest <see cref="RecentEntries"/> ledger rows, newest first.</summary>
    public async Task<WalletLedgerResponse> GetLedgerAsync(Guid playerId, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var recent = new List<LedgerEntryDto>();
        await using (var ledger = dataSource.CreateCommand(
            "SELECT currency, delta, reason, ref_battle_id, created_at, rule_version, challenge_id, cycle_key, status FROM wallet_ledger WHERE player_id = $1 ORDER BY id DESC LIMIT $2"))
        {
            ledger.Parameters.Add(new NpgsqlParameter { Value = playerId });
            ledger.Parameters.Add(new NpgsqlParameter { Value = RecentEntries });
            await using var reader = await ledger.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                recent.Add(new LedgerEntryDto(reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.GetString(8) == "released" ? null : reader.GetString(8)));   // a voided row says so
            }
        }

        return new WalletLedgerResponse(recent);
    }
}

/// <summary>
/// The wallet, the reward-rule admin (spec economy-rewards 2.1, 3.6, economy-challenges), the parked run facts' redrive and the
/// internal calls Runs makes (spec economy-split E7, E10).
/// </summary>
public static class EconomyEndpoints
{
    public static void MapEconomyEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/wallet", async (HttpContext context, WalletStore store, CancellationToken ct) =>
            Results.Ok(await store.GetAsync(context.User.Player().Id, ct))).RequireAuthorization();
        app.MapGet("/api/v1/wallet/ledger", async (HttpContext context, WalletStore store, CancellationToken ct) =>
            Results.Ok(await store.GetLedgerAsync(context.User.Player().Id, ct))).RequireAuthorization();

        app.MapPut("/api/v1/admin/reward-rules", async (HttpContext context, RewardRuleRequest? request, NpgsqlDataSource data,
            EconomyMigrations migrations, IOptions<EconomyOptions> options, TimeProvider clock, EconomyMetrics metrics,
            CancellationToken ct) =>
        {
            if (!context.User.IsEconomyAdmin())
            {
                metrics.RewardRuleChange("forbidden");
                return EconomyResults.AdminForbidden(metrics);
            }

            if (RewardRules.Validate(request, options.Value.MaxRewardAmount, clock.GetUtcNow()) is { } problem)
            {
                metrics.RewardRuleChange("invalid");
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid reward rule",
                    detail: problem.Detail,
                    extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.RewardRuleInvalid });
            }

            await migrations.EnsureMigratedAsync(ct);
            var player = context.User.Player();
            var rule = await RewardRules.PutAsync(data, request!, player.Id, player.Name, clock.GetUtcNow(), ct);
            metrics.RewardRuleChange("ok");
            return Results.Ok(rule.ToResponse());
        }).RequireAuthorization();

        app.MapPost("/api/v1/admin/reward-cycles/reset", async (HttpContext context, RewardCycleResetRequest? request,
            NpgsqlDataSource data, EconomyMigrations migrations, TimeProvider clock, EconomyMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsEconomyAdmin())
            {
                metrics.RewardCycleReset("forbidden");
                return EconomyResults.AdminForbidden(metrics);
            }

            if (RewardRules.ValidateReset(request) is { } problem)
            {
                metrics.RewardCycleReset("invalid");
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid cycle reset",
                    detail: problem.Detail,
                    extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.RewardRuleInvalid });
            }

            await migrations.EnsureMigratedAsync(ct);
            var admin = context.User.Player();
            var reset = await RewardRules.ResetAsync(data, request!, admin.Id, admin.Name, clock.GetUtcNow(), ct, accountsTable: "accounts");
            if (reset is null)
            {
                metrics.RewardCycleReset("unknown");
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Reset target unknown",
                    detail: "The challenge has no reward rule, or the player does not exist.",
                    extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.RewardTargetUnknown });
            }

            metrics.RewardCycleReset("ok");
            return Results.Ok(reset);
        }).RequireAuthorization();

        app.MapGet("/api/v1/admin/reward-rules", async (HttpContext context, NpgsqlDataSource data, EconomyMigrations migrations,
            EconomyMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsEconomyAdmin())
            {
                metrics.RewardRuleChange("forbidden");
                return EconomyResults.AdminForbidden(metrics);
            }

            await migrations.EnsureMigratedAsync(ct);
            var rules = await RewardRules.ListLatestAsync(data, ct);
            return Results.Ok(new RewardRuleListResponse([.. rules.Select(r => r.ToResponse())]));
        }).RequireAuthorization();

        // Spec economy-split E3, F20: the run facts the consumer parked are handled again, each in its own transaction.
        app.MapPost("/api/v1/admin/economy-runs/redrive", async (HttpContext context, EconomyRedriveRequest? request,
            FactRedrive<RunFactsHandler> redrive, FactRedrive<RunLockFactsHandler> lockRedrive, NpgsqlDataSource data,
            IOptions<Rpg.Hosting.Kafka.KafkaOptions> kafka,
            EconomyMigrations migrations, EconomyMetrics metrics, IOptions<SettlementOptions> settlement,
            IOptions<EconomyRunsOptions> economyRuns, CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return EconomyResults.OpsForbidden(metrics);
            }

            await migrations.EnsureMigratedAsync(ct);
            var paused = !EconomyRunsOptions.Runs(economyRuns.Value, settlement.Value);
            if (paused && !await IsLockFactAsync(data, kafka.Value.Topic(Rpg.Contracts.Facts.FactTopics.RunFacts), request?.EventId, ct))
            {
                // Settlement switched off pauses every payout (user 2026-12-07); a redrive would pay past the pause. A fact the
                // lock group parked (topic run.facts) is never a payout: name it (eventId) and it is redriven even now (4a).
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Payouts are paused",
                    detail: "Settlement:Enabled or EconomyRuns:Enabled is false: only a fact parked from run.facts (the lock group), named by its eventId, is redriven.");
            }

            var result = paused ? await lockRedrive.RunAsync(request!.EventId, ct) : await redrive.RunAsync(request?.EventId, ct);
            metrics.Redriven("economy_runs", result.Redriven);
            return Results.Ok(new EconomyRedriveResponse(result.Redriven, result.StillParked));
        }).RequireAuthorization();

        // Spec challenges 2.6, F25, F26: the parked challenge grants are handled again, each in its own transaction. Only
        // economy_grant_parked_events is read (a grant never goes through the payout handler); refused while settlement pauses
        // the grants, as the payouts' redrive.
        app.MapPost("/api/v1/admin/economy-grants/redrive", async (HttpContext context, EconomyRedriveRequest? request,
            FactRedrive<ChallengeGrantsHandler> redrive, EconomyMigrations migrations, EconomyMetrics metrics,
            IOptions<SettlementOptions> settlement, IOptions<EconomyGrantOptions> grants, CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return EconomyResults.OpsForbidden(metrics);
            }

            if (!ChallengeGrantsHandler.Runs(grants.Value, settlement.Value))
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Grants are paused",
                    detail: "Settlement:Enabled or EconomyGrants:Enabled is false: no grant is redriven while they are paused.");
            }

            await migrations.EnsureMigratedAsync(ct);
            var result = await redrive.RunAsync(request?.EventId, ct);
            metrics.Redriven("economy_grants", result.Redriven);
            return Results.Accepted(value: new EconomyRedriveResponse(result.Redriven, result.StillParked));
        }).RequireAuthorization();

        // Spec economy-split PR 5 (review): Economy's dead-lettered facts (economy.facts missing, an unreadable row) go out again.
        // A redriven fact arrives after newer facts of its player: consumers order a player's facts by AccountVersion (3.4).
        app.MapPost("/api/v1/admin/economy-outbox/redrive", async (HttpContext context, NpgsqlDataSource data,
            EconomyMigrations migrations, EconomyMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return EconomyResults.OpsForbidden(metrics);
            }

            await migrations.EnsureMigratedAsync(ct);
            await using var command = data.CreateCommand(
                """
                UPDATE economy_outbox SET dead_lettered_at = NULL, dead_letter_reason = NULL, attempts = 0, leased_until = NULL,
                  lease_token = NULL
                WHERE published_at IS NULL AND dead_lettered_at IS NOT NULL
                """);
            var rows = await command.ExecuteNonQueryAsync(ct);
            metrics.Redriven("economy_outbox", rows);
            return Results.Ok(new EconomyOutboxRedriveResponse(rows));
        }).RequireAuthorization();

        // ---- internal: Runs' calls (role economy-internal; never routed by the API's proxy, E2) ----------------------------
        var internalApi = app.MapGroup("/internal/v1/accounts/{playerId:guid}").RequireAuthorization();
        internalApi.MapPost("/run-start", RunStartAsync);
        internalApi.MapPost("/fence", FenceAsync);
    }

    private static async Task<bool> IsLockFactAsync(NpgsqlDataSource data, string lockTopic, Guid? eventId, CancellationToken ct)
    {
        if (eventId is not { } id)
        {
            return false;
        }

        // The topic names the group that parked it: run.verified is rpg-economy-runs (payouts), run.facts rpg-economy-locks.
        await using var command = data.CreateCommand("SELECT topic FROM economy_parked_events WHERE event_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        return await command.ExecuteScalarAsync(ct) is string topic && topic == lockTopic;   // as parked: with the prefix
    }

    /// <summary>Spec economy-split E7: 200 the pool │ 409 1412 │ 400 1409. Idempotent by run id.</summary>
    private static async Task<IResult> RunStartAsync(HttpContext context, Guid playerId, RunStartCheckRequest? request,
        RunLocks locks, CardSeedState seed, EconomyMetrics metrics, TimeProvider clock, CancellationToken ct)
    {
        if (!context.User.IsEconomyInternal())
        {
            return InternalForbidden(metrics);
        }

        if (request is null || request.RunId == Guid.Empty || request.Session < 1 || request.CharacterIds is not { Count: > 0 })
        {
            return EconomyResults.BadRequest("A run id, the account session (1 or more) and the party's character ids are required.");
        }

        if (!seed.Ready)
        {
            // The catalog is still being seeded (seconds after startup): a run started now would hold no pool and skip the
            // character check for good. Runs answers the client as for Economy down (E9).
            context.Response.Headers.RetryAfter = EconomyResults.RetryAfterSeconds;
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Card catalog loading",
                detail: "Economy is still loading the card catalog; try again in a few seconds.",
                extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.ServiceUnavailable });
        }

        var result = await locks.StartAsync(playerId, request, clock.GetUtcNow(), ct);
        return result.Outcome switch
        {
            RunStartOutcome.Locked or RunStartOutcome.Replayed => Results.Ok(result.Response),
            RunStartOutcome.SessionReplaced => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Account session replaced",
                detail: result.Detail, extensions: new Dictionary<string, object?>
                {
                    ["errorCode"] = ApiErrors.AccountSessionReplaced, ["currentSession"] = result.CurrentSession,
                }),
            RunStartOutcome.RunIdReused => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Run id reused",
                detail: result.Detail, extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.RequestKeyReused }),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Character not unlocked", detail: result.Detail,
                extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.CharacterLocked }),
        };
    }

    /// <summary>Spec economy-split E10: 204 │ 409 1412.</summary>
    private static async Task<IResult> FenceAsync(HttpContext context, Guid playerId, SessionFenceRequest? request, RunLocks locks,
        EconomyMetrics metrics, CancellationToken ct)
    {
        if (!context.User.IsEconomyInternal())
        {
            return InternalForbidden(metrics);
        }

        if (request is null || request.Session < 1)
        {
            return EconomyResults.BadRequest("The account session (session, 1 or more) is required.");
        }

        return await locks.FenceAsync(playerId, request.Session, ct) is { } fenced
            ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Account session replaced", detail: fenced.Detail,
                extensions: new Dictionary<string, object?>
                {
                    ["errorCode"] = ApiErrors.AccountSessionReplaced, ["currentSession"] = fenced.Current,
                })
            : Results.NoContent();
    }

    private static IResult InternalForbidden(EconomyMetrics metrics)
    {
        metrics.AuthForbidden(PlayerAuth.EconomyInternalRole);
        return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Economy internal role required",
            detail: "This endpoint is for Runs' service account (the economy-internal role).",
            extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.EconomyInternalRequired });
    }
}

/// <summary>Which parked run fact to handle again (its message id; null = every one).</summary>
public sealed record EconomyRedriveRequest(Guid? EventId = null);

/// <summary>How many parked facts were handled, and how many are still parked (they failed again).</summary>
public sealed record EconomyRedriveResponse(int Rows, int StillParked);

/// <summary>How many dead-lettered economy facts were put back for the relay (spec economy-split PR 5).</summary>
public sealed record EconomyOutboxRedriveResponse(int Rows);
