using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Serialization;
using Rpg.Economy;

namespace Rpg.GameServerApi.Runs.Steps;

/// <param name="ConditionsJson">The stored conditions, as text.</param>
/// <param name="ActionLogJson">The stored action log, as text.</param>
public sealed record BattleRow(string BattleId, Guid RunId, int RunSeq, Guid PlayerId, string Status, string Ruleset,
    string ConditionsJson, string ActionLogJson, DateTimeOffset SubmittedAt, int Attempts);

public enum SettlementResult { None, Rejected, NoReward, NoRule, BadId, IgnoredFact, AlreadyMarked, Granted }

/// <param name="Committed">False: someone else already decided this battle, nothing changed.</param>
/// <param name="Settlement">What the economy module did (null when no settlement ran).</param>
public sealed record CommitResult(bool Committed, SettlementResult Result, IReadOnlyList<Grant> Grants,
    SettlementSummary? Settlement = null);

/// <summary>Configuration section <c>Settlement</c> (spec settlement-outbox 3.7; read by Runs since spec economy-split E5). What a boss pays is a server-owned rule (spec economy-rewards), not configuration.</summary>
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
/// A battle's verdict and its settlement (spec battle-verify 3.2, settlement-outbox 2.2; Runs' since spec economy-split E5).
/// The verdict write is guarded by <c>status = 'Submitted'</c>: that conditional update, not a lock and not the queue, is what
/// makes a second copy a no-op.
/// </summary>
public static class BattleVerdicts
{
    /// <summary>
    /// The battle's verdict and settlement inside a transaction the caller owns and commits (a step verdict's, spec run-verify 2.2). With
    /// <paramref name="pending"/> the settlement leaves gems pending until the run's verified prefix reaches the battle.
    /// <see cref="CommitResult.Committed"/> false means the guarded update found the battle decided already: nothing was
    /// written and the caller should not commit on its account.
    /// </summary>
    public static async Task<CommitResult> CommitInTransactionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        BattleRow row, BattleVerdict verdict, SettlementOptions settlement, DateTimeOffset now, bool pending, CancellationToken ct)
    {
        await using (var update = new NpgsqlCommand(
            """
            UPDATE battle_sessions
            SET status = $2, verdict = $3, verified_at = $4, verifier_version = $5, attempts = attempts + 1
            WHERE battle_id = $1 AND status = 'Submitted'
            """, connection, transaction))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = row.BattleId });
            update.Parameters.Add(new NpgsqlParameter { Value = verdict.Status.ToString() });
            update.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Jsonb, Value = JsonSerializer.Serialize(verdict, RpgJson.Options),
            });
            update.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
            update.Parameters.Add(new NpgsqlParameter { Value = verdict.VerifierRulesetVersion });
            if (await update.ExecuteNonQueryAsync(ct) != 1)
            {
                return new CommitResult(false, SettlementResult.None, []);
            }
        }

        var result = verdict.Status == ReplayVerdict.Verified ? SettlementResult.NoReward : SettlementResult.Rejected;
        IReadOnlyList<Grant> grants = [];
        SettlementSummary? summary = null;
        if (settlement.Enabled && verdict.Status == ReplayVerdict.Verified
            && verdict.Outcome == BattleOutcome.Victory && verdict.Facts is { } facts
            && (facts.BossIds.Count > 0 || facts.Completions is { Count: > 0 }))
        {
            summary = await ChallengeSettlement.SettleAsync(connection, transaction,
                new SettlementContext(row.PlayerId, row.RunId, row.BattleId, row.Ruleset,
                    row.SubmittedAt + settlement.CycleClockOffset), facts, now, ct, pending);
            grants = summary.Grants;
            // A challenge with no rule outranks "already marked": the missing rule is what an operator must see.
            result = grants.Count > 0 ? SettlementResult.Granted
                : summary.Missing + summary.Retired > 0 ? SettlementResult.NoRule
                : summary.Claimed > 0 ? SettlementResult.AlreadyMarked
                : summary.BadIds > 0 ? SettlementResult.BadId
                : summary.IgnoredFacts > 0 ? SettlementResult.IgnoredFact
                : result;
        }

        return new CommitResult(true, result, grants, summary);
    }
}
