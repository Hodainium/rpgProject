using System.Diagnostics;
using Npgsql;
using Rpg.Contracts.Internal;
using Rpg.Economy;
using Rpg.Economy.Cards;

namespace Rpg.EconomyApi;

/// <summary>
/// Economy's own account table, <c>accounts</c> (spec economy-split E13), and its outbox: every account action writes its fact there
/// (E15).
/// </summary>
public sealed class EconomyAccounts : AccountSchema
{
    public override string AccountsTable => "accounts";

    public override string? FactsOutbox => EconomyFactWriter.OutboxTable;
}

public enum RunStartOutcome { Accepted, SessionReplaced, CharacterLocked }

/// <summary>A run-start call's outcome: the pool (Accepted), or the refusal's detail and the current session.</summary>
public sealed record RunStartResult(RunStartOutcome Outcome, RunStartCheckResponse? Response = null, string? Detail = null,
    long? CurrentSession = null);

/// <summary>
/// The internal calls Runs makes (spec economy-split E7, E10): the run start (fence, ownership and pool in one transaction under
/// the account lock) and the session fence of an abandon. A start stores nothing about the run (spec remove-run-lock RL3, RL4): Runs
/// writes the run with the pool it is answered, so a start Runs then fails to write leaves nothing behind. Against a dust the
/// account lock orders them: a dust first takes the card out of the pool; a start first has the card in it, and the dust then
/// takes it from the account only.
/// </summary>
public sealed class RunStarts(NpgsqlDataSource dataSource, EconomyMigrations migrations, AccountSchema schema, EconomyMetrics metrics)
{
    public async Task<RunStartResult> StartAsync(Guid playerId, RunStartCheckRequest request, DateTimeOffset now, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var result = await StartCoreAsync(playerId, request, now, ct);
        metrics.RunStartCheck(result.Outcome switch
        {
            RunStartOutcome.Accepted => "ok",
            RunStartOutcome.SessionReplaced => "session_replaced",
            _ => "character_locked",
        }, watch.Elapsed);
        return result;
    }

    private async Task<RunStartResult> StartCoreAsync(Guid playerId, RunStartCheckRequest request, DateTimeOffset now,
        CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await Exec(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", ct, "acct:" + playerId.ToString("D"));
        await Exec(connection, transaction,
            // An account a payout or an admin grant made first has no name yet (review): the first run start that knows it fills it.
            """
            INSERT INTO accounts (player_id, display_name, created_at) VALUES ($1, $2, $3)
            ON CONFLICT (player_id) DO UPDATE SET display_name = EXCLUDED.display_name
              WHERE accounts.display_name = '' AND EXCLUDED.display_name <> ''
            """,
            ct, playerId, request.DisplayName ?? "", now.ToUniversalTime());

        // Spec account-session 2.2: a run start is fenced by the session (no version: it is not a decision on the account's
        // contents), under the account lock and before anything changes.
        if (await CardStore.CheckFenceAsync(connection, transaction, playerId, new AccountFence(request.Session, null), ct, schema)
            is { } fenced)
        {
            return new RunStartResult(RunStartOutcome.SessionReplaced, Detail: fenced.Detail, CurrentSession: fenced.Current);
        }

        var snapshot = await CardStore.SnapshotForRunAsync(connection, transaction, playerId, request.CharacterIds, ct);
        if (snapshot.Problem is { } locked)
        {
            return new RunStartResult(RunStartOutcome.CharacterLocked, Detail: locked.Detail);
        }

        await transaction.CommitAsync(ct);
        return new RunStartResult(RunStartOutcome.Accepted, new RunStartCheckResponse(request.RunId, snapshot.Value?.UnlockedCharacterIds,
            snapshot.Value?.CardPool));
    }

    /// <summary>Spec economy-split E10: the session fence of an abandon (session only). Null when it holds, else the refusal.</summary>
    public async Task<CardProblem?> FenceAsync(Guid playerId, long session, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await Exec(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", ct, "acct:" + playerId.ToString("D"));
        var problem = await CardStore.CheckFenceAsync(connection, transaction, playerId, new AccountFence(session, null), ct, schema);
        await transaction.CommitAsync(ct);
        metrics.Fence(problem is null ? "ok" : "session_replaced");
        return problem;
    }

    private static async Task Exec(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct,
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
