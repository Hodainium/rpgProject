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

/// <summary>Configuration section <c>Settlement</c> (spec settlement-outbox 3.7; read by the payout consumer since spec economy-split E3). What a boss pays is a server-owned rule (spec economy-rewards), not configuration.</summary>
public sealed class SettlementOptions
{
    public const string Section = "Settlement";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Added to a battle's <c>submitted_at</c> for the cycle key and <c>ends_at</c> (spec economy-challenges 1.2), so a test can
    /// land in next week or after an event's end. Honoured in Development only; anywhere else it is ignored with a warning.
    /// </summary>
    public TimeSpan CycleClockOffset { get; set; } = TimeSpan.Zero;
}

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
