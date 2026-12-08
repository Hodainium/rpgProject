using Npgsql;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Economy;
using Rpg.Contracts.Facts;
using Rpg.Economy;

namespace Rpg.EconomyApi;

/// <summary>
/// Spec economy-split PR 4b (roadmap: "two e2e scenarios need the bot to win"): a Development-only gem grant on the admin API, as
/// <c>server reward</c> and <c>server card-rate</c> are admin tools, so a scenario that tests packs gets its gems without beating a
/// boss first. One transaction under the account lock: a ledger row (reason <c>admin_grant</c>, key <c>admin-grant:{requestKey}</c>)
/// and the wallet, the account version raised like every wallet writer. A retried request is answered from its ledger row; the same
/// key for another player or amount is 409 1408. Mapped only when the environment is Development: elsewhere it does not exist.
/// </summary>
public static class GemGrants
{
    public const int MaxGems = 100_000;
    public const string Reason = "admin_grant";

    public static void MapGemGrant(this WebApplication app)
    {
        if (!app.Environment.IsDevelopment())
        {
            return;
        }

        app.MapPost("/api/v1/admin/gems/grant", async (HttpContext context, AdminGemGrantRequest? request, NpgsqlDataSource data,
            EconomyMigrations migrations, WalletCache wallets, EconomyMetrics metrics, TimeProvider clock, CancellationToken ct) =>
        {
            if (!context.User.IsEconomyAdmin())
            {
                return EconomyResults.AdminForbidden(metrics);
            }

            if (request is null || request.RequestKey == Guid.Empty || request.Gems is < 1 or > MaxGems
                || request.PlayerId == Guid.Empty)
            {
                return EconomyResults.BadRequest($"A request key and 1 to {MaxGems} gems are required.");
            }

            var caller = context.User.Player();
            var playerId = request.PlayerId ?? caller.Id;
            await migrations.EnsureMigratedAsync(ct);
            var result = await GrantAsync(data, playerId, request.PlayerId is null ? caller.Name : "", request.RequestKey,
                request.Gems, clock.GetUtcNow(), ct);
            if (result is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Request key reused",
                    detail: $"Request key {request.RequestKey:D} was used for another grant.",
                    extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.RequestKeyReused });
            }

            await wallets.InvalidateAsync(playerId);
            return Results.Ok(result);
        }).RequireAuthorization();
    }

    /// <summary>Null when the key was used for another player or amount.</summary>
    private static async Task<AdminGemGrantResponse?> GrantAsync(NpgsqlDataSource data, Guid playerId, string displayName,
        Guid requestKey, int gems, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var key = $"admin-grant:{requestKey:D}";
        // The key first (review: two grants with one key for two players would both pass the check under their own account
        // locks, and the second insert would be a 500), then the account, always in that order.
        await ExecAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", ct, key);
        await ExecAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", ct, "acct:" + playerId.ToString("D"));
        await ExecAsync(connection, transaction,
            "INSERT INTO accounts (player_id, display_name, created_at) VALUES ($1, $2, $3) ON CONFLICT (player_id) DO NOTHING",
            ct, playerId, displayName, now.ToUniversalTime());

        await using (var earlier = new NpgsqlCommand(
                         "SELECT player_id, delta FROM wallet_ledger WHERE idempotency_key = $1", connection, transaction))
        {
            earlier.Parameters.Add(new NpgsqlParameter { Value = key });
            await using var reader = await earlier.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                if (reader.GetGuid(0) != playerId || reader.GetInt32(1) != gems)
                {
                    return null;
                }

                await reader.CloseAsync();
                return new AdminGemGrantResponse(playerId, await BalanceAsync(connection, transaction, playerId, ct), Replayed: true);
            }
        }

        await ExecAsync(connection, transaction,
            """
            INSERT INTO wallet_ledger (player_id, currency, delta, reason, idempotency_key, created_at, status, released_at)
            VALUES ($1, 'gems', $2, $3, $4, $5, 'released', $5)
            """, ct, playerId, gems, Reason, key, now.ToUniversalTime());
        long balance, accountVersion;
        await using (var wallet = new NpgsqlCommand(
            """
            INSERT INTO wallets (player_id, gems, account_version, updated_at) VALUES ($1, $2, 1, $3)
            ON CONFLICT (player_id) DO UPDATE
              SET gems = wallets.gems + EXCLUDED.gems, account_version = wallets.account_version + 1, updated_at = EXCLUDED.updated_at
            RETURNING gems, account_version
            """, connection, transaction))
        {
            wallet.Parameters.Add(new NpgsqlParameter { Value = playerId });
            wallet.Parameters.Add(new NpgsqlParameter { Value = (long)gems });
            wallet.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
            await using var reader = await wallet.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            balance = reader.GetInt64(0);
            accountVersion = reader.GetInt64(1);
        }

        // Spec economy-split E15: every gem credit has its fact, this one too (reason admin_grant: Development only).
        await EconomyFactWriter.WriteAsync(connection, transaction, EconomyFactWriter.OutboxTable, EconomyFactIds.GemsCredited(key),
            EconomyFactTypes.GemsCredited, playerId, Guid.Empty,
            new GemsCredited(gems, balance, GemsCreditedReasons.AdminGrant, null, null, null, null, null, accountVersion), now, ct);
        await transaction.CommitAsync(ct);
        return new AdminGemGrantResponse(playerId, balance, Replayed: false);
    }

    private static async Task<long> BalanceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid playerId,
        CancellationToken ct)
    {
        await using var select = new NpgsqlCommand("SELECT gems FROM wallets WHERE player_id = $1", connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = playerId });
        return await select.ExecuteScalarAsync(ct) is long gems ? gems : 0;
    }

    private static async Task ExecAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct,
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
