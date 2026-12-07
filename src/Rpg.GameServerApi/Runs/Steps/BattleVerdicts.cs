using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Serialization;

namespace Rpg.GameServerApi.Runs.Steps;

/// <param name="ConditionsJson">The stored conditions, as text.</param>
/// <param name="ActionLogJson">The stored action log, as text.</param>
public sealed record BattleRow(string BattleId, Guid RunId, int RunSeq, Guid PlayerId, string Status, string Ruleset,
    string ConditionsJson, string ActionLogJson, DateTimeOffset SubmittedAt, int Attempts);

/// <param name="Committed">False: someone else already decided this battle, nothing changed.</param>
public sealed record CommitResult(bool Committed);

/// <summary>
/// A battle's verdict (spec battle-verify 3.2; Runs' since spec economy-split E5). The write is guarded by
/// <c>status = 'Submitted'</c>: that conditional update, not a lock and not the queue, is what makes a second copy a no-op.
/// Nothing is paid here (spec economy-split E3): the battle pays when its <c>ActionVerified</c> is consumed.
/// </summary>
public static class BattleVerdicts
{
    /// <summary>
    /// The battle's verdict inside a transaction the caller owns and commits (a step verdict's, spec run-verify 2.2).
    /// <see cref="CommitResult.Committed"/> false means the guarded update found the battle decided already: nothing was
    /// written.
    /// </summary>
    public static async Task<CommitResult> CommitInTransactionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        BattleRow row, BattleVerdict verdict, DateTimeOffset now, CancellationToken ct)
    {
        await using var update = new NpgsqlCommand(
            """
            UPDATE battle_sessions
            SET status = $2, verdict = $3, verified_at = $4, verifier_version = $5, attempts = attempts + 1
            WHERE battle_id = $1 AND status = 'Submitted'
            """, connection, transaction);
        update.Parameters.Add(new NpgsqlParameter { Value = row.BattleId });
        update.Parameters.Add(new NpgsqlParameter { Value = verdict.Status.ToString() });
        update.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Jsonb, Value = JsonSerializer.Serialize(verdict, RpgJson.Options),
        });
        update.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
        update.Parameters.Add(new NpgsqlParameter { Value = verdict.VerifierRulesetVersion });
        return new CommitResult(await update.ExecuteNonQueryAsync(ct) == 1);
    }
}
