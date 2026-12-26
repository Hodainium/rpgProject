using System.Text.Json;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.Verification;

namespace Rpg.GameServerApi.Runs;

// Spec economy-split E16: moved from Rpg.Economy. The aggregator is run authority; it lived in the economy module only while
// settlement and the prefix shared a transaction. Since PR 3 (E3) it pays nothing: a battle is paid when its ActionVerified,
// written here as the prefix reaches it, is consumed.

/// <summary>Spec run-verify 3.4 (<c>Verify:*</c>), read by the aggregator.</summary>
public sealed class RunVerifyOptions
{
    public const string Section = "Verify";

    /// <summary>Rollbacks a run may have; the next rejection ends it (<c>Rejected</c>).</summary>
    public int MaxRollbacks { get; set; } = 3;

    /// <summary>The <c>Retry-After</c> of a <c>1107</c> (the floor just played is not verified yet).</summary>
    public TimeSpan GateRetryAfter { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Longest step the upload accepts (actions between two snapshot-bearing actions).</summary>
    public int MaxStepActions { get; set; } = 500;
}

/// <summary>What one aggregation changed, for the caller's facts and metrics.</summary>
/// <param name="Result">advanced | waiting | rolled_back | rejected | won | noop (the <c>rpg_fanin_total</c> label).</param>
public sealed record AggregateResult(string Result, int VerifiedSeq, int FloorsVerified, bool StatusChanged,
    StepMismatchReason? Reason = null, int RejectedStepNo = -1)
{
    public static AggregateResult NoOp(int verifiedSeq = 0) => new("noop", verifiedSeq, 0, false);

    /// <summary>The run's row or its floors changed.</summary>
    public bool Changed => Result != "noop" && Result != "waiting" || FloorsVerified > 0;
}

/// <summary>
/// The fan-in aggregator (spec run-verify 2.3): a pure function of table state, called inside the transaction of
/// whatever just changed it (a step verdict, or the upload that stores the client's seq 1). It advances the run's verified
/// prefix over contiguous verified steps whose ends meet the next start (writing each action's <c>ActionVerified</c>, which
/// Economy pays from: spec economy-split E3), verifies floors, ends a won run, and rolls a run back (2.4) when a step is
/// rejected or a link is broken; a rejection that ends the run writes its final fact, <c>RunRejected</c> (E19). Running it twice changes nothing: the
/// prefix only moves forward and every write is guarded. No game rule runs here: it compares strings and numbers.
/// </summary>
public static class RunAggregator
{
    private sealed record RunRow(string Status, int Epoch, int VerifiedSeq, int? EndSeq, string? GenesisHash, int Rollbacks,
        int LastSeq);

    private sealed record StepRow(int Epoch, int StepNo, int FromSeq, int ToSeq, string Kind, string Status, string? StartHash,
        string? EndHash, string? VerdictJson);

    public static async Task<AggregateResult> RunAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        RunVerifyOptions options, DateTimeOffset now, CancellationToken ct)
    {
        if (await LockAsync(connection, transaction, runId, ct) is not { } run)
        {
            return AggregateResult.NoOp();
        }

        var result = await RunCoreAsync(connection, transaction, runId, run, options, now, ct);
        if (result.Changed)
        {
            await WriteFactsAsync(connection, transaction, runId, run, result, now, ct);
        }
        else if (run.Status is "Lost" or "Abandoned" && run.LastSeq == 0)
        {
            // An ended run with nothing left to verify but its genesis step (abandoned before any upload): that step's verdict
            // is what makes it a verified run (G22's shared check; a no-op once written).
            await RunFacts.RunVerifiedIfCompleteAsync(connection, transaction, runId, now, ct);
        }

        return result;
    }

    /// <summary>
    /// Spec game-analytics G10, G22: the facts of what this pass changed, in its transaction, from the run as it was locked
    /// (<paramref name="before"/>) and as the tables hold it now. Every id is deterministic, so a pass run again writes nothing new.
    /// </summary>
    private static async Task WriteFactsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        RunRow before, AggregateResult result, DateTimeOffset now, CancellationToken ct, string rejectedReason = RunRejectedReasons.Replay)
    {
        if (await RunFacts.ReadRunAsync(connection, transaction, runId, ct) is not { } after)
        {
            return;
        }

        if (after.VerifiedSeq > before.VerifiedSeq)
        {
            // The prefix moved within the epoch the pass started in (a rollback in this pass starts the next one after it).
            await RunFacts.PrefixAdvancedAsync(connection, transaction, after.PlayerId, runId,
                new PrefixAdvanced(before.Epoch, after.VerifiedSeq), now, ct);
            await RunFacts.ActionsVerifiedAsync(connection, transaction, after.PlayerId, runId, before.VerifiedSeq + 1,
                after.VerifiedSeq, now, ct);
        }

        if (result.FloorsVerified > 0)
        {
            await RunFacts.FloorsVerifiedAtAsync(connection, transaction, after.PlayerId, runId, before.Epoch, now, ct);
        }

        if (result.Result is "rolled_back" or "rejected")
        {
            await RunFacts.RunRolledBackAsync(connection, transaction, after.PlayerId, runId, after.Epoch, now, ct);
        }

        if (result.StatusChanged)
        {
            await RunFacts.RunEndedAsync(connection, transaction, runId, now, ct);
        }

        if (result.Result == "rejected")
        {
            await RunFacts.RunRejectedIfRejectedAsync(connection, transaction, runId, rejectedReason, now, ct);
        }

        await RunFacts.RunVerifiedIfCompleteAsync(connection, transaction, runId, now, ct);
    }

    private static async Task<AggregateResult> RunCoreAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid runId, RunRow run, RunVerifyOptions options, DateTimeOffset now, CancellationToken ct)
    {
        var verified = run.VerifiedSeq;
        var floorsVerified = 0;
        var statusChanged = false;

        // The anchor rule: the client's seq 1 against the server's own rebuilt start.
        if (verified == 0)
        {
            if (run.GenesisHash is null && await GenesisRejectedAsync(connection, transaction, runId, ct) is { } refused)
            {
                // The server could not even rebuild the start (an unknown structure or character, a malformed request): no player
                // can play that run, and there is nothing verified to return to. End it instead of leaving it stuck.
                return await EndRunAsync(connection, transaction, runId, run, refused, -1, 0, "Genesis", now, ct);
            }

            if (run.GenesisHash is null || await ClaimedHashAsync(connection, transaction, runId, 1, ct) is not { } claimed)
            {
                return AggregateResult.NoOp();
            }

            if (!string.Equals(claimed, run.GenesisHash, StringComparison.Ordinal))
            {
                return await EndRunAsync(connection, transaction, runId, run, StepMismatchReason.GenesisMismatch, -1, 1,
                    "Genesis", now, ct);
            }

            verified = 1;
            await ExecuteAsync(connection, transaction, "UPDATE runs SET verified_seq = 1 WHERE run_id = $1 AND verified_seq < 1", ct, runId);
            // Floor 0 was entered by the genesis step, so its digest is the genesis verdict's.
            await using var genesisVerdict = new NpgsqlCommand(
                "SELECT verdict::text FROM run_steps WHERE run_id = $1 AND kind = 'genesis' AND status = 'Verified' LIMIT 1",
                connection, transaction);
            genesisVerdict.Parameters.Add(new NpgsqlParameter { Value = runId });
            if (await genesisVerdict.ExecuteScalarAsync(ct) is string genesisJson && FloorDigestOf(genesisJson) is { } genesisDigest)
            {
                await ExecuteAsync(connection, transaction,
                    "UPDATE run_floors SET digest = $3::jsonb WHERE run_id = $1 AND floor = $2", ct, runId, genesisDigest.Floor,
                    genesisDigest.Json);
            }
        }

        var advanced = verified != run.VerifiedSeq;
        while (true)
        {
            var next = await NextStepAsync(connection, transaction, runId, verified, ct);
            if (next is null || next.Status is "Pending" or "Voided")
            {
                break;
            }

            if (next.Status == "Rejected")
            {
                var (reason, mismatchSeq) = ReasonOf(next.VerdictJson);
                // What this pass verified before the bad step counts: its floors are verified before the rollback.
                var floors = advanced ? await VerifyFloorsAsync(connection, transaction, runId, verified, now, ct) : 0;
                var rolled = await RollBackAsync(connection, transaction, runId, run, verified, reason, next.StepNo, mismatchSeq,
                    options, now, ct);
                return rolled with { FloorsVerified = floors };
            }

            var previousEnd = await EndHashAsync(connection, transaction, runId, verified, run.GenesisHash, ct);
            if (!string.Equals(previousEnd, next.StartHash, StringComparison.Ordinal))
            {
                var floors = advanced ? await VerifyFloorsAsync(connection, transaction, runId, verified, now, ct) : 0;
                var rolled = await RollBackAsync(connection, transaction, runId, run, verified, StepMismatchReason.LinkBroken,
                    next.StepNo, next.ToSeq, options, now, ct);
                return rolled with { FloorsVerified = floors };
            }

            // Spec run-verify 2.6 (user, 2026-12-05): the step that reaches a Lost run's end covers it only when the verifier's
            // own state there (run_actions.verified_snapshot, hash-id-lists H12) has the run Lost: the replay itself ended the
            // run. The claimed hash covers the status, so a verified step always has it; without it the run stays unverified.
            if (run.Status == "Lost" && next.ToSeq >= run.LastSeq
                && !await ReplayEndedLostAsync(connection, transaction, runId, next.ToSeq, ct))
            {
                break;
            }

            verified = next.ToSeq;
            advanced = true;
            await ExecuteAsync(connection, transaction,
                "UPDATE runs SET verified_seq = $2 WHERE run_id = $1 AND verified_seq < $2", ct, runId, verified);
            if (FloorDigestOf(next.VerdictJson) is { } digest)
            {
                await ExecuteAsync(connection, transaction,
                    "UPDATE run_floors SET digest = $3::jsonb WHERE run_id = $1 AND floor = $2", ct, runId, digest.Floor, digest.Json);
            }
        }

        if (advanced)
        {
            floorsVerified = await VerifyFloorsAsync(connection, transaction, runId, verified, now, ct);
        }

        var result = advanced ? "advanced" : "waiting";
        // A win needs its end step verified (the replay checked the run is actually won), not just a verified prefix: without
        // an end step there is nothing that proved the victory.
        if (run.Status == "Verifying" && run.EndSeq is { } endSeq && verified >= endSeq
            && await EndStepVerifiedAsync(connection, transaction, runId, endSeq, ct))
        {
            await ExecuteAsync(connection, transaction,
                "UPDATE runs SET status = 'Won', ended_at = $2 WHERE run_id = $1 AND status = 'Verifying'", ct, runId,
                now.ToUniversalTime());
            // The last floor is never left by a next_floor: the verified win is what verifies it.
            await ExecuteAsync(connection, transaction,
                "UPDATE run_floors SET end_seq = $2 WHERE run_id = $1 AND end_seq IS NULL AND verified_at IS NULL", ct, runId, endSeq);
            floorsVerified += await VerifyFloorsAsync(connection, transaction, runId, verified, now, ct);
            statusChanged = true;
            result = "won";
        }

        return new AggregateResult(result, verified, floorsVerified, statusChanged);
    }

    // ---- rollback and rejection (2.4) -----------------------------------------------------------------------------

    private static Task<AggregateResult> RollBackAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        RunRow run, int rollbackTo, StepMismatchReason reason, int stepNo, int seq, RunVerifyOptions options,
        DateTimeOffset now, CancellationToken ct)
    {
        // A run that is not in play cannot be resumed from a rollback; it just ends (a Lost run with a cheated step pays nothing).
        var terminal = run.Rollbacks + 1 > options.MaxRollbacks || run.Status is not ("Active" or "Verifying");
        return RollBackCoreAsync(connection, transaction, runId, run, rollbackTo, reason, stepNo, seq, terminal, "Step", now, ct);
    }

    /// <summary>A start that disagrees with the anchor: no rollback target exists, the run ends.</summary>
    private static Task<AggregateResult> EndRunAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        RunRow run, StepMismatchReason reason, int stepNo, int seq, string kind, DateTimeOffset now, CancellationToken ct) =>
        RollBackCoreAsync(connection, transaction, runId, run, 0, reason, stepNo, seq, true, kind, now, ct);

    /// <summary>
    /// Spec economy-split E19, F26: an operator closes a run whose step is dead-lettered for good. The terminal rollback the
    /// verifier would do (the tail after the verified prefix archived, epoch + 1, its <c>run_rollbacks</c> row with reason
    /// <c>Operator</c>, the client told 1108 with reason <c>Operator</c>) and its facts, the final one <c>RunRejected</c>
    /// (Operator). The caller holds the run row lock and has checked the run is not final.
    /// </summary>
    public static async Task<AggregateResult> RejectByOperatorAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid runId, DateTimeOffset now, CancellationToken ct)
    {
        if (await LockAsync(connection, transaction, runId, ct) is not { } run)
        {
            return AggregateResult.NoOp();
        }

        var result = await RollBackCoreAsync(connection, transaction, runId, run, run.VerifiedSeq, null, -1, 0, true, "Operator",
            now, ct);
        await WriteFactsAsync(connection, transaction, runId, run, result, now, ct, RunRejectedReasons.Operator);
        return result;
    }

    /// <param name="reason">The step's mismatch; null for an operator's reject (recorded and told as <c>Operator</c>).</param>
    private static async Task<AggregateResult> RollBackCoreAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid runId, RunRow run, int rollbackTo, StepMismatchReason? reason, int stepNo, int seq, bool terminal, string kind,
        DateTimeOffset now, CancellationToken ct)
    {
        var category = reason is { } mismatch ? CategoryOf(mismatch) : RunRejectedReasons.Operator;
        // Nothing to unpay (spec economy-split F8): a rollback starts after the verified prefix, and only the prefix's battles
        // were ever written as ActionVerified, so none of the battles dropped here was paid.
        var voidedBattles = await ExecuteCountAsync(connection, transaction,
            """
            INSERT INTO battle_sessions_voided (battle_id, run_id, run_seq, seed, ruleset_version, conditions, action_log, status,
              submitted_at, verdict, verified_at, verifier_version, attempts, epoch, voided_at)
            SELECT battle_id, run_id, run_seq, seed, ruleset_version, conditions, action_log, status, submitted_at, verdict,
              verified_at, verifier_version, attempts, $3, $4
            FROM battle_sessions WHERE run_id = $1 AND run_seq > $2
            """,
            ct, runId, rollbackTo, run.Epoch, now.ToUniversalTime());
        await ExecuteAsync(connection, transaction, "DELETE FROM battle_sessions WHERE run_id = $1 AND run_seq > $2", ct, runId, rollbackTo);
        var voidedActions = await ExecuteCountAsync(connection, transaction,
            """
            INSERT INTO run_actions_voided (run_id, seq, floor, type, action, state_hash, snapshot, verified_snapshot, played_at, received_at, epoch, voided_at)
            SELECT run_id, seq, floor, type, action, state_hash, snapshot, verified_snapshot, played_at, received_at, $3, $4
            FROM run_actions WHERE run_id = $1 AND seq > $2
            """, ct, runId, rollbackTo, run.Epoch, now.ToUniversalTime());
        await ExecuteAsync(connection, transaction, "DELETE FROM run_actions WHERE run_id = $1 AND seq > $2", ct, runId, rollbackTo);

        // The genesis step is the anchor, not part of the dropped log.
        await ExecuteAsync(connection, transaction,
            "UPDATE run_steps SET status = 'Voided' WHERE run_id = $1 AND to_seq > $2 AND kind <> 'genesis' AND status <> 'Voided'",
            ct, runId, rollbackTo);
        await ExecuteAsync(connection, transaction,
            // The digests stay: only steps inside the verified prefix write one, and the prefix is exactly what is kept.
            "UPDATE run_floors SET end_seq = NULL, verified_at = NULL WHERE run_id = $1 AND end_seq > $2", ct, runId, rollbackTo);
        // The floors past the one the kept log stands on (a next_floor that was dropped had stored the next seed, spec
        // read-optimization 2.6): one left behind would be marked verified by a later win. None was ever current: a floor is
        // current only once the one before is verified, and the verified prefix is kept.
        await ExecuteAsync(connection, transaction,
            """
            DELETE FROM run_floors WHERE run_id = $1
              AND floor > (SELECT count(*) FROM run_actions WHERE run_id = $1 AND type = 'next_floor')
            """, ct, runId);

        var epoch = run.Epoch + 1;
        if (terminal)
        {
            await ExecuteAsync(connection, transaction,
                """
                UPDATE runs SET status = 'Rejected', epoch = $2, last_seq = LEAST(last_seq, $3), rollbacks = rollbacks + 1,
                  end_seq = NULL, ended_at = COALESCE(ended_at, $4), rollback_reason = $5 WHERE run_id = $1
                """, ct, runId, epoch, rollbackTo, now.ToUniversalTime(), category);
        }
        else
        {
            // The floor the player is on at the checkpoint: one per next_floor stored up to it.
            await ExecuteAsync(connection, transaction,
                """
                UPDATE runs SET status = 'Active', epoch = $2, last_seq = $3, rollbacks = rollbacks + 1, end_seq = NULL,
                  claimed_run_hash = NULL, ended_at = NULL, rollback_reason = $4,
                  current_floor = (SELECT count(*) FROM run_actions WHERE run_id = $1 AND type = 'next_floor' AND seq <= $3)
                WHERE run_id = $1
                """, ct, runId, epoch, rollbackTo, category);
        }

        // The rollback's record (spec drop-kafka 3.3): one row per rollback, keyed by the epoch it starts. A redelivered step
        // never gets here twice (its step is no longer Pending, the run row lock orders deciders); the key is the last guard.
        // The anti-cheat kind is CategoryOf(reason).
        await ExecuteAsync(connection, transaction,
            """
            INSERT INTO run_rollbacks (run_id, epoch, rollback_to_seq, rejected_step_no, reason, voided_actions, voided_battles,
              terminal, mismatch_seq, rolled_back_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10) ON CONFLICT DO NOTHING
            """, ct, runId, epoch, rollbackTo, stepNo, reason?.ToString() ?? RunRejectedReasons.Operator, voidedActions, voidedBattles, terminal, seq,
            now.ToUniversalTime());
        return new AggregateResult(terminal ? "rejected" : "rolled_back", rollbackTo, 0, true, reason, stepNo);
    }

    /// <summary>The coarse reason a client is told (1108's <c>reason</c>) and the anti-cheat <c>kind</c>: a small fixed set.</summary>
    public static string CategoryOf(StepMismatchReason reason) => reason switch
    {
        StepMismatchReason.StateHashMismatch or StepMismatchReason.SnapshotHashMismatch or StepMismatchReason.GenesisMismatch
            or StepMismatchReason.NotWon => "StateMismatch",
        StepMismatchReason.ActionRefused or StepMismatchReason.ConditionsMismatch or StepMismatchReason.BattleMismatch
            or StepMismatchReason.WrongSetup => "Illegal",
        StepMismatchReason.ForeignSeed => "Seed",
        StepMismatchReason.LinkBroken => "Link",
        _ => "Malformed",
    };

    // ---- reads and small writes -----------------------------------------------------------------------------------

    private static async Task<RunRow?> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        CancellationToken ct)
    {
        await using var select = new NpgsqlCommand(
            """
            SELECT status, epoch, verified_seq, end_seq, genesis_hash, rollbacks, last_seq
            FROM runs WHERE run_id = $1 FOR UPDATE
            """, connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = runId });
        await using var reader = await select.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new RunRow(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt32(5), reader.GetInt32(6))
            : null;
    }

    private static async Task<string?> ClaimedHashAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        int seq, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand("SELECT state_hash FROM run_actions WHERE run_id = $1 AND seq = $2",
            connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = runId });
        select.Parameters.Add(new NpgsqlParameter { Value = seq });
        return await select.ExecuteScalarAsync(ct) as string;
    }

    /// <summary>The step that starts at <paramref name="fromSeq"/>, the latest epoch's if several exist.</summary>
    private static async Task<StepRow?> NextStepAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        int fromSeq, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand(
            """
            SELECT epoch, step_no, from_seq, to_seq, kind, status, start_hash, end_hash, verdict::text
            FROM run_steps WHERE run_id = $1 AND from_seq = $2 AND kind <> 'genesis' AND status <> 'Voided'
            ORDER BY epoch DESC, step_no DESC LIMIT 1
            """, connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = runId });
        select.Parameters.Add(new NpgsqlParameter { Value = fromSeq });
        await using var reader = await select.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new StepRow(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetString(4),
                reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8))
            : null;
    }

    /// <summary>Whether the verifier's own state at <paramref name="seq"/> has the run Lost.</summary>
    private static async Task<bool> ReplayEndedLostAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        int seq, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand(
            "SELECT 1 FROM run_actions WHERE run_id = $1 AND seq = $2 AND verified_snapshot -> 'run' ->> 'status' = 'Lost'",
            connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = runId });
        select.Parameters.Add(new NpgsqlParameter { Value = seq });
        return await select.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> EndStepVerifiedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        int endSeq, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand(
            "SELECT 1 FROM run_steps WHERE run_id = $1 AND to_seq = $2 AND kind = 'end' AND status = 'Verified' LIMIT 1",
            connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = runId });
        select.Parameters.Add(new NpgsqlParameter { Value = endSeq });
        return await select.ExecuteScalarAsync(ct) is not null;
    }

    /// <summary>The reason a Rejected genesis step gives (the server's own rebuild failed), or null when it is not rejected.</summary>
    private static async Task<StepMismatchReason?> GenesisRejectedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid runId, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand(
            "SELECT verdict::text FROM run_steps WHERE run_id = $1 AND kind = 'genesis' AND status = 'Rejected' LIMIT 1",
            connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = runId });
        return await select.ExecuteScalarAsync(ct) is string verdict ? ReasonOf(verdict).Reason : null;
    }

    /// <summary>The verified end of the step that ended at <paramref name="seq"/> (the anchor for seq 1).</summary>
    private static async Task<string?> EndHashAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        int seq, string? genesisHash, CancellationToken ct)
    {
        if (seq == 1)
        {
            return genesisHash;
        }

        await using var select = new NpgsqlCommand(
            "SELECT end_hash FROM run_steps WHERE run_id = $1 AND to_seq = $2 AND status = 'Verified' ORDER BY epoch DESC LIMIT 1",
            connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = runId });
        select.Parameters.Add(new NpgsqlParameter { Value = seq });
        return await select.ExecuteScalarAsync(ct) as string;
    }

    /// <summary>
    /// Marks the floors the verified prefix has reached the end of, and makes the next one current (spec read-optimization 2.6):
    /// its seed is stored since <c>next_floor</c>, and the stairs give it out from now on. Only while the run is in play: a floor
    /// verified after an abandon or a death does not move the run, so its end and its verified fact name the same floor.
    /// </summary>
    private static async Task<int> VerifyFloorsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        int verified, DateTimeOffset now, CancellationToken ct)
    {
        var floors = await ExecuteCountAsync(connection, transaction,
            """
            UPDATE run_floors SET verified_at = $3
            WHERE run_id = $1 AND end_seq IS NOT NULL AND end_seq <= $2 AND verified_at IS NULL
            """, ct, runId, verified, now.ToUniversalTime());
        if (floors > 0)
        {
            await ExecuteAsync(connection, transaction,
                """
                UPDATE runs r SET current_floor = r.current_floor + 1
                WHERE r.run_id = $1 AND r.status = 'Active'
                  AND EXISTS (SELECT 1 FROM run_floors WHERE run_id = $1 AND floor = r.current_floor AND verified_at IS NOT NULL)
                  AND EXISTS (SELECT 1 FROM run_floors WHERE run_id = $1 AND floor = r.current_floor + 1)
                """, ct, runId);
        }

        return floors;
    }

    private static (StepMismatchReason Reason, int Seq) ReasonOf(string? verdictJson)
    {
        if (verdictJson is null)
        {
            return (StepMismatchReason.MalformedRequest, 0);
        }

        try
        {
            var verdict = JsonSerializer.Deserialize<StepVerdict>(verdictJson, RpgJson.Options);
            return verdict?.Mismatch is { } mismatch ? (mismatch.Reason, mismatch.Seq) : (StepMismatchReason.MalformedRequest, 0);
        }
        catch (JsonException)
        {
            return (StepMismatchReason.MalformedRequest, 0);
        }
    }

    /// <summary>The floor digest of a verified step, when it entered a floor (<c>floor</c> is read, the rest is opaque).</summary>
    private static (int Floor, string Json)? FloorDigestOf(string? verdictJson)
    {
        if (verdictJson is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(verdictJson);
            return document.RootElement.TryGetProperty("floorDigest", out var digest)
                   && digest.ValueKind == JsonValueKind.Object
                   && digest.TryGetProperty("floor", out var floor) && floor.TryGetInt32(out var number)
                ? (number, digest.GetRawText())
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        CancellationToken ct, params object[] values) => await ExecuteCountAsync(connection, transaction, sql, ct, values);

    private static async Task<int> ExecuteCountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        CancellationToken ct, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return await command.ExecuteNonQueryAsync(ct);
    }
}
