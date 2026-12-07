using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;

namespace Rpg.Verification;

/// <summary>
/// The one writer of run facts (spec game-analytics G10, G22): every change a fact reports writes it through the outbox, in
/// the caller's transaction, so a fact exists exactly when its change committed (F10). Ids are deterministic (G5) and the
/// insert skips an id already stored, so writing the same fact twice is one row. No game rule runs here: it copies what the
/// tables hold.
/// </summary>
public static class RunFacts
{
    /// <summary>The schema version every fact type is written at (v1 for all, G11).</summary>
    public const int SchemaVersion = 1;

    private static readonly HashSet<string> Terminal = [nameof(RunStatus.Won), nameof(RunStatus.Lost),
        nameof(RunStatus.Abandoned), nameof(RunStatus.Rejected)];

    // ---- run.actions ----------------------------------------------------------------------------------------------

    /// <summary>
    /// The actions one upload (or the end endpoint) newly stored, as one outbox row (G4); empty writes nothing. Returns whether
    /// a row was written. <paramref name="rowId"/>: the backfill's own row id (3.2a); the live path's by default.
    /// </summary>
    public static Task<bool> ActionsAcceptedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid playerId,
        Guid runId, int epoch, IReadOnlyList<RunActionAccepted> actions, DateTimeOffset now, CancellationToken ct,
        Guid? rowId = null)
    {
        if (actions.Count == 0)
        {
            return Task.FromResult(false);
        }

        var envelopes = actions.Select(a => new FactEnvelope<RunActionAccepted>(FactIds.Action(runId, epoch, a.Seq),
            FactTypes.RunActionAccepted, SchemaVersion, now, playerId, runId, a)).ToList();
        return InsertRowAsync(connection, transaction, rowId ?? FactIds.ActionsRow(runId, epoch, actions[0].Seq), playerId,
            FactTypes.RunActionAccepted, JsonSerializer.Serialize(envelopes, RpgJson.Options), actions.Count, ct);
    }

    // ---- run.facts ------------------------------------------------------------------------------------------------

    public static Task<bool> RunStartedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid playerId, Guid runId,
        RunStarted fact, DateTimeOffset now, CancellationToken ct) =>
        InsertOneAsync(connection, transaction, FactIds.Started(runId), FactTypes.RunStarted, playerId, runId, fact, now, ct);

    public static Task<bool> PrefixAdvancedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid playerId,
        Guid runId, PrefixAdvanced fact, DateTimeOffset now, CancellationToken ct) =>
        InsertOneAsync(connection, transaction, FactIds.Prefix(runId, fact.Epoch, fact.VerifiedSeq), FactTypes.PrefixAdvanced,
            playerId, runId, fact, now, ct);

    /// <summary>The rollback that started <paramref name="epoch"/>, as <c>run_rollbacks</c> records it; nothing when absent.</summary>
    public static async Task<bool> RunRolledBackAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid playerId,
        Guid runId, int epoch, DateTimeOffset now, CancellationToken ct)
    {
        RunRolledBack fact;
        await using (var select = new NpgsqlCommand(
                         """
                         SELECT rollback_to_seq, rejected_step_no, reason, voided_actions, voided_battles, terminal, rolled_back_at
                         FROM run_rollbacks WHERE run_id = $1 AND epoch = $2
                         """, connection, transaction))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = runId });
            select.Parameters.Add(new NpgsqlParameter { Value = epoch });
            await using var reader = await select.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return false;
            }

            fact = new RunRolledBack(epoch, reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3),
                reader.GetInt32(4), reader.GetBoolean(5), reader.GetFieldValue<DateTimeOffset>(6));
        }

        return await InsertOneAsync(connection, transaction, FactIds.Rollback(runId, epoch), FactTypes.RunRolledBack, playerId,
            runId, fact, now, ct);
    }

    /// <summary>
    /// The floors an aggregator pass verified: those whose <c>verified_at</c> is the pass's own time (a verified floor is never
    /// reset, so its id, one per floor, is final). Each carries its digest.
    /// </summary>
    public static Task<int> FloorsVerifiedAtAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid playerId,
        Guid runId, int epoch, DateTimeOffset verifiedAt, CancellationToken ct) =>
        FloorsVerifiedAsync(connection, transaction, playerId, runId, epoch, verifiedAt, verifiedAt, ct);

    /// <summary>
    /// The run's verified floors, each with its digest: those verified at <paramref name="verifiedAt"/>, or every one (null,
    /// the backfill). Returns the rows written.
    /// </summary>
    private static async Task<int> FloorsVerifiedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid playerId, Guid runId, int epoch, DateTimeOffset? verifiedAt, DateTimeOffset now, CancellationToken ct)
    {
        var facts = new List<FloorVerified>();
        await using (var select = new NpgsqlCommand(
                         """
                         SELECT floor, end_seq, verified_at, digest::text FROM run_floors
                         WHERE run_id = $1 AND ($2::timestamptz IS NULL OR verified_at = $2) AND verified_at IS NOT NULL
                           AND end_seq IS NOT NULL
                         ORDER BY floor
                         """, connection, transaction))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = runId });
            select.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz, Value = (object?)verifiedAt?.ToUniversalTime() ?? DBNull.Value,
            });
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                facts.Add(new FloorVerified(epoch, reader.GetInt32(0), reader.GetInt32(1),
                    reader.GetFieldValue<DateTimeOffset>(2), Json(reader.IsDBNull(3) ? "null" : reader.GetString(3))));
            }
        }

        var rows = 0;
        foreach (var fact in facts)
        {
            rows += await InsertOneAsync(connection, transaction, FactIds.Floor(runId, fact.Floor), FactTypes.FloorVerified,
                playerId, runId, fact, now, ct) ? 1 : 0;
        }

        return rows;
    }

    /// <summary>
    /// <c>RunEnded</c> for the run as the table holds it now. Writes nothing unless its status is terminal; the id carries the
    /// status, so a Lost run rejected later gets a second fact (G19).
    /// </summary>
    public static async Task<bool> RunEndedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        DateTimeOffset now, CancellationToken ct)
    {
        if (await ReadRunAsync(connection, transaction, runId, ct) is not { } run || !Terminal.Contains(run.Status))
        {
            return false;
        }

        return await InsertOneAsync(connection, transaction, FactIds.Ended(runId, run.Status), FactTypes.RunEnded, run.PlayerId, runId,
            new RunEnded(Enum.Parse<RunStatus>(run.Status), run.Epoch, run.LastSeq, run.VerifiedSeq, run.CurrentFloor,
                run.EndedAt ?? now), now, ct);
    }

    // ---- run.verified ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The actions <paramref name="fromSeq"/>..<paramref name="toSeq"/> that just entered the verified prefix, as one outbox
    /// row (G22). Final: rollbacks never cut below the prefix (I1, I2).
    /// </summary>
    public static async Task ActionsVerifiedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid playerId,
        Guid runId, int fromSeq, int toSeq, DateTimeOffset now, CancellationToken ct)
    {
        if (toSeq < fromSeq)
        {
            return;
        }

        var actions = await ReadActionsAsync(connection, transaction, runId, fromSeq, toSeq, ct);
        await VerifiedRowAsync(connection, transaction, playerId, runId, actions, FactIds.VerifiedRow(runId, fromSeq, toSeq), now,
            ct);
    }

    /// <summary>
    /// Verified actions as one outbox row with the given id (G22); empty writes nothing. Returns whether it wrote. A battle
    /// action carries its stored verdict's facts and outcome (spec economy-split E3): what Economy pays from. The backfill
    /// passes <paramref name="withVerdicts"/> false: history from before the cutover was paid by the old path, so its facts
    /// carry nothing to pay from (F5: pre-4h facts have no <c>Facts</c>).
    /// </summary>
    private static async Task<bool> VerifiedRowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid playerId,
        Guid runId, IReadOnlyList<RunActionAccepted> actions, Guid rowId, DateTimeOffset now, CancellationToken ct,
        bool withVerdicts = true)
    {
        if (actions.Count == 0)
        {
            return false;
        }

        var verdicts = withVerdicts
            ? await ReadBattleVerdictsAsync(connection, transaction, runId, actions[0].Seq, actions[^1].Seq, ct)
            : [];
        var envelopes = actions.Select(a =>
        {
            var verdict = verdicts.GetValueOrDefault(a.Seq);
            return new FactEnvelope<ActionVerified>(FactIds.Verified(runId, a.Seq), FactTypes.ActionVerified, SchemaVersion, now,
                playerId, runId,
                new ActionVerified(a.Epoch, a.Seq, a.Floor, a.Action, a.PlayedAt, a.ReceivedAt, now, verdict.Facts, verdict.Outcome));
        }).ToList();
        return await InsertRowAsync(connection, transaction, rowId, playerId, FactTypes.ActionVerified,
            JsonSerializer.Serialize(envelopes, RpgJson.Options), envelopes.Count, ct);
    }

    /// <summary>Where an unreadable stored verdict is reported (the API sets it at startup; elsewhere nothing is logged).</summary>
    public static ILogger Logger { get; set; } = NullLogger.Instance;

    /// <summary>
    /// The facts and outcome of the run's verified battles (a battle Verified, as the old settlement required) in <paramref name="fromSeq"/>..<paramref name="toSeq"/>, by seq, as
    /// their stored verdicts hold them (spec economy-split 3.1). A verdict without them, or one that does not read, gives nulls:
    /// the fact then carries nothing to pay from, never a guess. Facts that are there but do not read are logged and counted
    /// (<c>rpg_verdict_facts_unreadable_total</c>).
    /// </summary>
    private static async Task<Dictionary<int, (BattleFacts? Facts, BattleOutcome? Outcome)>> ReadBattleVerdictsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId, int fromSeq, int toSeq, CancellationToken ct)
    {
        var verdicts = new Dictionary<int, (BattleFacts?, BattleOutcome?)>();
        await using var select = new NpgsqlCommand(
            """
            SELECT run_seq, verdict -> 'facts', verdict ->> 'outcome', battle_id FROM battle_sessions
            WHERE run_id = $1 AND run_seq BETWEEN $2 AND $3 AND verdict IS NOT NULL AND status = 'Verified'
            """, connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = runId });
        select.Parameters.Add(new NpgsqlParameter { Value = fromSeq });
        select.Parameters.Add(new NpgsqlParameter { Value = toSeq });
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            BattleFacts? facts = null;
            if (!reader.IsDBNull(1))
            {
                try
                {
                    facts = JsonSerializer.Deserialize<BattleFacts>(reader.GetString(1), RpgJson.Options);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A contract break between the verdict's writer and this reader: the fact goes out without Facts (the run
                    // is not held for a server bug) and the battle is unpaid. Reported loudly: the runbook in spec economy-split
                    // (PR 3, "Unreadable verdict facts") credits it by hand.
                    facts = null;
                    // Counted and logged once the transaction commits: a retried or rolled-back attempt says nothing, so the log
                    // lines and the counter agree (the runbook reads both).
                    FactMetrics.VerdictFactsUnreadable();
                    var (battleId, seq, message) = (reader.GetString(3), reader.GetInt32(0), ex.Message);
                    FactTally.OnCommit(() => Logger.LogError(
                        "Battle {BattleId} (run {RunId}, seq {Seq}): its stored verdict's facts do not read ({Message}); its ActionVerified carries no Facts, so it is not paid",
                        battleId, runId, seq, message));
                }
            }

            BattleOutcome? outcome = !reader.IsDBNull(2) && Enum.TryParse<BattleOutcome>(reader.GetString(2), out var parsed)
                && Enum.IsDefined(parsed)
                ? parsed
                : null;
            verdicts[reader.GetInt32(0)] = (facts, outcome);
        }

        return verdicts;
    }

    /// <summary>
    /// The shared check (G22): writes <c>RunVerified</c> once the run is verified (G14): Won, or Lost / Abandoned with its
    /// verified seq at its last seq; never for a Rejected one. Call it wherever a run's status or prefix
    /// changes; the id makes a repeated call a no-op. <paramref name="verifiedAt"/>: when the run became verified, if not
    /// <paramref name="now"/> (the backfill reads it from the run's steps). Returns whether a row was written.
    /// It is one of the run's two final facts (spec economy-split E19): written only through the guarded
    /// <c>runs.final_fact</c>, so a run that got <c>RunRejected</c> never gets it too.
    /// </summary>
    public static async Task<bool> RunVerifiedIfCompleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid runId, DateTimeOffset now, CancellationToken ct, DateTimeOffset? verifiedAt = null)
    {
        if (await ReadRunAsync(connection, transaction, runId, ct) is not { } run)
        {
            return false;
        }

        var complete = run.Status == nameof(RunStatus.Won)
                       || (run.Status is nameof(RunStatus.Lost) or nameof(RunStatus.Abandoned) && run.VerifiedSeq >= run.LastSeq);
        if (!complete)
        {
            return false;
        }

        if (run.VerifiedSeq == 0)
        {
            // A run abandoned before any upload: 0 of 0 actions, but its genesis step can still be rejected (the server could
            // not rebuild the start), which ends it Rejected. Verified only once the genesis step is (I3: never taken back).
            await using var genesis = new NpgsqlCommand(
                "SELECT 1 FROM run_steps WHERE run_id = $1 AND kind = 'genesis' AND status = 'Verified'", connection, transaction);
            genesis.Parameters.Add(new NpgsqlParameter { Value = runId });
            if (await genesis.ExecuteScalarAsync(ct) is null)
            {
                return false;
            }
        }

        if (await ClaimFinalAsync(connection, transaction, runId, FinalVerified, ct) is FinalClaim.Taken)
        {
            return false;
        }

        long partyMoves;
        await using (var moves = new NpgsqlCommand(
                         // battle_sessions holds live battles only: a rollback moves the voided tail's to battle_sessions_voided.
                         """
                         SELECT COALESCE(sum(jsonb_array_length(action_log->'actions')), 0)::bigint FROM battle_sessions
                         WHERE run_id = $1 AND jsonb_typeof(action_log->'actions') = 'array'
                         """, connection, transaction))
        {
            moves.Parameters.Add(new NpgsqlParameter { Value = runId });
            partyMoves = (long)(await moves.ExecuteScalarAsync(ct))!;
        }

        var written = await InsertOneAsync(connection, transaction, FactIds.RunVerified(runId), FactTypes.RunVerified, run.PlayerId,
            runId, new RunVerified(Enum.Parse<RunStatus>(run.Status), run.Ruleset, run.CharacterIds, run.LastSeq,
                run.CurrentFloor, partyMoves, run.StartedAt, verifiedAt ?? now), now, ct);
        if (written)
        {
            FinalFactWritten(FinalVerified, "none");
        }

        return written;
    }

    // ---- the final fact (spec economy-split E19) --------------------------------------------------------------------

    /// <summary><c>runs.final_fact</c> of a run that got <c>RunVerified</c>.</summary>
    public const string FinalVerified = "verified";

    /// <summary><c>runs.final_fact</c> of a run that got <c>RunRejected</c>.</summary>
    public const string FinalRejected = "rejected";

    private enum FinalClaim { New, Again, Taken }

    /// <summary>
    /// Claims the run's one final fact for <paramref name="kind"/>: <c>New</c> when this call set it, <c>Again</c> when it was
    /// set to the same kind before (the fact's id makes the write a no-op), <c>Taken</c> when the run has the other one.
    /// </summary>
    private static async Task<FinalClaim> ClaimFinalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        string kind, CancellationToken ct)
    {
        await using var claim = new NpgsqlCommand(
            """
            WITH claimed AS (UPDATE runs SET final_fact = $2 WHERE run_id = $1 AND final_fact IS NULL RETURNING 1)
            SELECT CASE WHEN EXISTS (SELECT 1 FROM claimed) THEN 'new'
                        WHEN (SELECT final_fact FROM runs WHERE run_id = $1) = $2 THEN 'again' ELSE 'taken' END
            """, connection, transaction);
        claim.Parameters.Add(new NpgsqlParameter { Value = runId });
        claim.Parameters.Add(new NpgsqlParameter { Value = kind });
        return await claim.ExecuteScalarAsync(ct) switch
        {
            "new" => FinalClaim.New,
            "again" => FinalClaim.Again,
            _ => FinalClaim.Taken,
        };
    }

    /// <summary>
    /// Writes <c>RunRejected</c> (spec economy-split E19) when the run's status is Rejected and it has no other final fact:
    /// <paramref name="reason"/> is a <see cref="RunRejectedReasons"/> value. A repeated call is a no-op. Returns whether a row
    /// was written. <paramref name="rejectedAt"/> is the backfill's: the run's <c>ended_at</c>, not the time it runs.
    /// </summary>
    public static async Task<bool> RunRejectedIfRejectedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid runId, string reason, DateTimeOffset now, CancellationToken ct, DateTimeOffset? rejectedAt = null)
    {
        if (await ReadRunAsync(connection, transaction, runId, ct) is not { Status: nameof(RunStatus.Rejected) } run
            || await ClaimFinalAsync(connection, transaction, runId, FinalRejected, ct) is FinalClaim.Taken)
        {
            return false;
        }

        var written = await InsertOneAsync(connection, transaction, FactIds.RunRejected(runId), FactTypes.RunRejected, run.PlayerId,
            runId, new RunRejected(reason, run.VerifiedSeq, run.StartedAt, rejectedAt ?? now), now, ct);
        if (written)
        {
            FinalFactWritten(FinalRejected, reason.ToLowerInvariant());
        }

        return written;
    }

    /// <summary><c>rpg_final_facts_total</c> (spec economy-split 5): fact verified | rejected, reason none | replay | operator.</summary>
    private static void FinalFactWritten(string fact, string reason) => FactMetrics.FinalFact(fact, reason);

    /// <summary>
    /// A time as Postgres stores it (UTC, whole microseconds, truncated as Npgsql writes it): an action's times in
    /// <c>RunActionAccepted</c> must equal the ones <c>ActionVerified</c> and the backfill read back from <c>run_actions</c>.
    /// </summary>
    public static DateTimeOffset AsStored(DateTimeOffset time)
    {
        var utc = time.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    // ---- the backfill (G12, 3.2a) --------------------------------------------------------------------------------------

    /// <summary>The actions per backfill outbox row, as an upload's at most (3.2a).</summary>
    public const int BackfillRowActions = 50;

    /// <summary>
    /// Writes the facts of one run from before the cutover (G12, 3.2a), from its tables, with the live ids, in the order the
    /// live path would have: <c>RunStarted</c>; the stored actions received before <paramref name="cutoff"/> in rows of up to
    /// 50 per epoch (each action's epoch derived as the live path stamped it); each <c>RunRolledBack</c>; each verified floor;
    /// the current <c>PrefixAdvanced</c>; <c>RunEnded</c> for an ended run; then on <c>run.verified</c> the verified actions
    /// received before the cutoff and <c>RunVerified</c> for a verified run. Voided actions are not sent. Whatever the live path
    /// already wrote is skipped by its id. One exception: <c>PrefixAdvanced</c> carries the run's current epoch (its id has the epoch), so
    /// for a run rolled back after its last advance the live path's copy (older epoch) is not matched and it arrives twice
    /// under two ids; analytics keeps the highest prefix, so the projection is the same. Returns the outbox rows written.
    /// </summary>
    public static async Task<int> BackfillRunAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        DateTimeOffset cutoff, DateTimeOffset now, CancellationToken ct)
    {
        if (await ReadRunAsync(connection, transaction, runId, ct) is not { } run)
        {
            return 0;
        }

        var rows = 0;
        rows += Count(await RunStartedAsync(connection, transaction, run.PlayerId, runId,
            new RunStarted(run.Ruleset, run.RunStructureId, run.CharacterIds, run.StartedAt), now, ct));

        var actions = (await ReadActionsAsync(connection, transaction, runId, 1, int.MaxValue, ct))
            .Where(a => a.ReceivedAt < cutoff).ToList();
        foreach (var epoch in actions.GroupBy(a => a.Epoch).OrderBy(g => g.Key))
        {
            foreach (var chunk in epoch.Chunk(BackfillRowActions))
            {
                rows += Count(await ActionsAcceptedAsync(connection, transaction, run.PlayerId, runId, epoch.Key, chunk, now, ct,
                    FactIds.BackfillActionsRow(runId, epoch.Key, chunk[0].Seq)));
            }
        }

        var epochs = new List<int>();
        await using (var select = new NpgsqlCommand("SELECT epoch FROM run_rollbacks WHERE run_id = $1 ORDER BY epoch",
                         connection, transaction))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = runId });
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                epochs.Add(reader.GetInt32(0));
            }
        }

        foreach (var epoch in epochs)
        {
            rows += Count(await RunRolledBackAsync(connection, transaction, run.PlayerId, runId, epoch, now, ct));
        }

        rows += await FloorsVerifiedAsync(connection, transaction, run.PlayerId, runId, run.Epoch, null, now, ct);
        if (run.VerifiedSeq > 0)
        {
            rows += Count(await PrefixAdvancedAsync(connection, transaction, run.PlayerId, runId,
                new PrefixAdvanced(run.Epoch, run.VerifiedSeq), now, ct));
        }

        rows += Count(await RunEndedAsync(connection, transaction, runId, now, ct));

        foreach (var chunk in actions.Where(a => a.Seq <= run.VerifiedSeq).Chunk(BackfillRowActions))
        {
            rows += Count(await VerifiedRowAsync(connection, transaction, run.PlayerId, runId, chunk,
                FactIds.BackfillVerifiedRow(runId, chunk[0].Seq, chunk[^1].Seq), now, ct, withVerdicts: false));
        }

        // When the run became verified: its last verified step (the backfill runs long after; now would misdate the boards).
        DateTimeOffset? verifiedAt;
        await using (var steps = new NpgsqlCommand(
                         "SELECT max(verified_at) FROM run_steps WHERE run_id = $1 AND status = 'Verified'", connection, transaction))
        {
            steps.Parameters.Add(new NpgsqlParameter { Value = runId });
            verifiedAt = await steps.ExecuteScalarAsync(ct) is DateTime at ? new DateTimeOffset(at, TimeSpan.Zero) : run.EndedAt;
        }

        rows += Count(await RunVerifiedIfCompleteAsync(connection, transaction, runId, now, ct, verifiedAt));
        rows += Count(await RunRejectedBackfillAsync(connection, transaction, run, runId, now, ct));
        return rows;
    }

    private static int Count(bool written) => written ? 1 : 0;

    /// <summary>
    /// Spec economy-split E19: a Rejected run's final fact, for runs rejected before PR 3 (migration 0021 set their
    /// <c>final_fact</c>, so the claim is "again" and the fact is written once by its id): the API's startup job
    /// (<c>FinalFactBackfill</c>) and the analytics backfill call it. The reason is the run's
    /// <c>rollback_reason</c> when an operator rejected it, else <c>Replay</c> (the verifier was the only other way to reject);
    /// <c>RejectedAt</c> is its <c>ended_at</c>.
    /// </summary>
    public static async Task<bool> RunRejectedBackfillAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid runId, DateTimeOffset now, CancellationToken ct) =>
        await ReadRunAsync(connection, transaction, runId, ct) is { } run
        && await RunRejectedBackfillAsync(connection, transaction, run, runId, now, ct);

    private static async Task<bool> RunRejectedBackfillAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunRow run, Guid runId, DateTimeOffset now, CancellationToken ct)
    {
        if (run.Status != nameof(RunStatus.Rejected))
        {
            return false;
        }

        await using var select = new NpgsqlCommand("SELECT rollback_reason FROM runs WHERE run_id = $1", connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = runId });
        var reason = await select.ExecuteScalarAsync(ct) as string == RunRejectedReasons.Operator
            ? RunRejectedReasons.Operator
            : RunRejectedReasons.Replay;
        return await RunRejectedIfRejectedAsync(connection, transaction, runId, reason, now, ct, run.EndedAt ?? now);
    }

    // ---- reads ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// The run's stored actions <paramref name="fromSeq"/>..<paramref name="toSeq"/>, battles put back into their action as
    /// uploaded. The epoch each was accepted in is derived (spec 3.2a: <c>run_actions</c> has no epoch column): the epoch of
    /// the latest rollback that cut below it, or 0.
    /// </summary>
    public static async Task<IReadOnlyList<RunActionAccepted>> ReadActionsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid runId, int fromSeq, int toSeq, CancellationToken ct)
    {
        var actions = new List<RunActionAccepted>();
        await using var select = new NpgsqlCommand(
            """
            SELECT a.seq, a.floor, a.action::text, a.played_at, a.received_at, b.battle_id, b.conditions::text, b.action_log::text,
              COALESCE((SELECT max(r.epoch) FROM run_rollbacks r WHERE r.run_id = a.run_id AND r.rollback_to_seq < a.seq), 0)
            FROM run_actions a LEFT JOIN battle_sessions b ON b.run_id = a.run_id AND b.run_seq = a.seq
            WHERE a.run_id = $1 AND a.seq BETWEEN $2 AND $3
            ORDER BY a.seq
            """, connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = runId });
        select.Parameters.Add(new NpgsqlParameter { Value = fromSeq });
        select.Parameters.Add(new NpgsqlParameter { Value = toSeq });
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var action = JsonSerializer.Deserialize<RunAction>(reader.GetString(2), RpgJson.Options)!;
            if (!reader.IsDBNull(5))
            {
                action = action with
                {
                    Battle = new BattleSubmission(reader.GetString(5),
                        JsonSerializer.Deserialize<BattleSnapshot>(reader.GetString(6), RpgJson.Options)!,
                        JsonSerializer.Deserialize<ActionLog>(reader.GetString(7), RpgJson.Options)!),
                };
            }

            actions.Add(new RunActionAccepted(reader.GetInt32(8), reader.GetInt32(0), reader.GetInt32(1), action,
                reader.GetFieldValue<DateTimeOffset>(3), reader.GetFieldValue<DateTimeOffset>(4)));
        }

        return actions;
    }

    /// <summary>The run row as the facts need it.</summary>
    public sealed record RunRow(Guid PlayerId, string Status, int Epoch, int LastSeq, int VerifiedSeq, int CurrentFloor,
        string Ruleset, IReadOnlyList<string> CharacterIds, DateTimeOffset StartedAt, DateTimeOffset? EndedAt,
        string RunStructureId);

    public static async Task<RunRow?> ReadRunAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        CancellationToken ct)
    {
        await using var select = new NpgsqlCommand(
            """
            SELECT player_id, status, epoch, last_seq, verified_seq, current_floor, ruleset_version, character_ids,
              started_at, ended_at, run_structure_id
            FROM runs WHERE run_id = $1
            """, connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = runId });
        await using var reader = await select.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new RunRow(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4),
                reader.GetInt32(5), reader.GetString(6), reader.GetFieldValue<string[]>(7),
                reader.GetFieldValue<DateTimeOffset>(8), reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
                reader.GetString(10))
            : null;
    }

    // ---- writes ---------------------------------------------------------------------------------------------------

    private static Task<bool> InsertOneAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid eventId, string type,
        Guid playerId, Guid runId, T payload, DateTimeOffset now, CancellationToken ct) =>
        InsertRowAsync(connection, transaction, eventId, playerId, type,
            JsonSerializer.Serialize(new FactEnvelope<T>(eventId, type, SchemaVersion, now, playerId, runId, payload),
                RpgJson.Options), 1, ct);

    private static async Task<bool> InsertRowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid rowId,
        Guid playerId, string type, string payloadJson, int facts, CancellationToken ct)
    {
        var inserted = await OutboxWriter.InsertAsync(connection, transaction,
            new OutboxMessage(rowId, OutboxDestination.Kafka, FactTypes.TopicOf(type), playerId.ToString("D"), type, payloadJson),
            ct, skipIfExists: true);
        if (inserted)
        {
            FactMetrics.RowWritten(type, facts);
        }
        else
        {
            FactMetrics.RowSkipped(type);
        }

        return inserted;
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
