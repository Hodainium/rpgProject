using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;

namespace Rpg.GameServerApi.Runs.Steps;

/// <summary>A step and the run it belongs to.</summary>
public sealed record StepRow(Guid RunId, int Epoch, int StepNo, int FromSeq, int ToSeq, string Kind, string Status, int Attempts,
    Guid PlayerId, string RunStatus, int RunEpoch, string Ruleset, string StructureId, string[] CharacterIds, int LastSeq,
    DateTimeOffset CreatedAt, string? CardPoolJson = null, DateTimeOffset? RequeuedAt = null, int RequeueGen = 0);   // CardPoolJson: runs.card_pool, fixed at run start (spec card-collection 2.5)

/// <summary>
/// What a step needs to run: the request JSON and the battle sessions it contains (for their verdicts). <see cref="StepStore.BuildAsync"/>
/// returns null while a step is not ready (step 1 starts from the server's own start snapshot, which the genesis job writes).
/// </summary>
public sealed record StepInput(string RequestJson, IReadOnlyDictionary<string, BattleRow> Battles);

/// <param name="Committed">False: the step was decided already (or voided); nothing changed.</param>
/// <param name="Aggregate">What the aggregator did in the same transaction.</param>
/// <param name="Battles">The battles whose verdict the step committed.</param>
public sealed record StepCommit(bool Committed, AggregateResult? Aggregate, IReadOnlyList<BattleRow> Battles);

/// <summary>
/// Runs' Postgres access for steps (spec run-verify 2.2, 2.3; moved from the worker by spec economy-split E16). The step verdict
/// is a guarded <c>UPDATE … WHERE status = 'Pending'</c>: that conditional update, not a lock, is what makes a second copy of a
/// result a no-op. The battle verdicts, the aggregator and the facts all share its transaction (nothing is paid here: spec
/// economy-split E3).
/// </summary>
public sealed class StepStore(NpgsqlDataSource dataSource)
{
    /// <summary>Spec data-retention DR2: whether the run was compacted (its steps but the Rejected ones deleted).</summary>
    public async Task<bool> RunCompactedAsync(Guid runId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT compacted_at IS NOT NULL FROM runs WHERE run_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = runId });
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task<StepRow?> LoadAsync(Guid runId, int epoch, int stepNo, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await LoadAsync(connection, null, runId, epoch, stepNo, ct);
    }

    /// <summary>The same, on the caller's connection and transaction.</summary>
    public static async Task<StepRow?> LoadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid runId, int epoch,
        int stepNo, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT s.run_id, s.epoch, s.step_no, s.from_seq, s.to_seq, s.kind, s.status, s.attempts, r.player_id, r.status,
                   r.epoch, r.ruleset_version, r.run_structure_id, r.character_ids, r.last_seq, s.created_at, r.card_pool::text, s.requeued_at,
                   s.requeue_gen
            FROM run_steps s JOIN runs r ON r.run_id = s.run_id
            WHERE s.run_id = $1 AND s.epoch = $2 AND s.step_no = $3
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = runId });
        command.Parameters.Add(new NpgsqlParameter { Value = epoch });
        command.Parameters.Add(new NpgsqlParameter { Value = stepNo });
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new StepRow(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4),
                reader.GetString(5), reader.GetString(6), reader.GetInt32(7), reader.GetGuid(8), reader.GetString(9),
                reader.GetInt32(10), reader.GetString(11), reader.GetString(12), reader.GetFieldValue<string[]>(13),
                reader.GetInt32(14), reader.GetFieldValue<DateTimeOffset>(15), reader.IsDBNull(16) ? null : reader.GetString(16),
                reader.IsDBNull(17) ? null : reader.GetFieldValue<DateTimeOffset>(17), reader.GetInt32(18))
            : null;
    }

    /// <summary>
    /// Builds the <see cref="StepRequest"/> from Postgres alone (spec run-verify 3.3): the setup and the floor seeds are the
    /// server's, the snapshot, the actions and the hashes are the claims being verified.
    /// </summary>
    public async Task<StepInput?> BuildAsync(StepRow step, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var seeds = new Dictionary<int, string>();
        await using (var select = new NpgsqlCommand("SELECT floor, floor_seed FROM run_floors WHERE run_id = $1 ORDER BY floor", connection))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = step.RunId });
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                seeds[reader.GetInt32(0)] = reader.GetInt64(1).ToString();
            }
        }

        // Spec card-collection 2.5: the run's item pool was fixed at run start and comes from `runs` (with the step's own row, no
        // second query), never from the client.
        IReadOnlyList<string>? cardPool = step.CardPoolJson is { } pool ? JsonSerializer.Deserialize<List<string>>(pool, RpgJson.Options) : null;

        var kind = Enum.Parse<StepKind>(step.Kind, ignoreCase: true);
        JsonElement? startSnapshot = null;
        string? startHash = null;
        var actions = new List<RunActionRequest>();
        var battles = new Dictionary<string, BattleRow>();
        string? endRunHash = null;
        if (kind != StepKind.Genesis)
        {
            // Spec hash-id-lists H12: the verifier's own state at the checkpoint once the step ending there is verified, else the
            // client's claim (checked against its claimed hash by the step itself).
            await using (var select = new NpgsqlCommand(
                "SELECT COALESCE(verified_snapshot, snapshot)::text, state_hash FROM run_actions WHERE run_id = $1 AND seq = $2", connection))
            {
                select.Parameters.Add(new NpgsqlParameter { Value = step.RunId });
                select.Parameters.Add(new NpgsqlParameter { Value = step.FromSeq });
                await using var reader = await select.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    startSnapshot = reader.IsDBNull(0) ? null : Parse(reader.GetString(0));
                    startHash = reader.GetString(1);
                }
            }

            if (step.FromSeq == 1)
            {
                // Step 1 starts from the server's own copy of the start, never the client's: the client's seq 1 snapshot may differ
                // from it on fields the run hash does not cover. (Until the genesis job has written it, the step is not ready.)
                await using var genesis = new NpgsqlCommand("SELECT genesis_snapshot::text FROM runs WHERE run_id = $1", connection);
                genesis.Parameters.Add(new NpgsqlParameter { Value = step.RunId });
                if (await genesis.ExecuteScalarAsync(ct) is not string own)
                {
                    return null;
                }

                startSnapshot = Parse(own);
            }



            await using (var select = new NpgsqlCommand(
                """
                SELECT a.seq, a.action::text, a.state_hash, a.played_at, b.battle_id, b.conditions::text, b.action_log::text,
                       b.status, b.run_seq, b.submitted_at, b.attempts, b.ruleset_version
                FROM run_actions a LEFT JOIN battle_sessions b ON b.run_id = a.run_id AND b.run_seq = a.seq
                WHERE a.run_id = $1 AND a.seq > $2 AND a.seq <= $3 ORDER BY a.seq
                """, connection))
            {
                select.Parameters.Add(new NpgsqlParameter { Value = step.RunId });
                select.Parameters.Add(new NpgsqlParameter { Value = step.FromSeq });
                select.Parameters.Add(new NpgsqlParameter { Value = step.ToSeq });
                await using var reader = await select.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var action = JsonSerializer.Deserialize<RunAction>(reader.GetString(1), RpgJson.Options)!;
                    if (!reader.IsDBNull(4))
                    {
                        var conditionsJson = reader.GetString(5);
                        var logJson = reader.GetString(6);
                        action = action with
                        {
                            Battle = new BattleSubmission(reader.GetString(4),
                                JsonSerializer.Deserialize<BattleSnapshot>(conditionsJson, RpgJson.Options)!,
                                JsonSerializer.Deserialize<ActionLog>(logJson, RpgJson.Options)!),
                        };
                        battles[reader.GetString(4)] = new BattleRow(reader.GetString(4), step.RunId, reader.GetInt32(8),
                            step.PlayerId, reader.GetString(7), reader.GetString(11), conditionsJson, logJson,
                            reader.GetFieldValue<DateTimeOffset>(9), reader.GetInt32(10));
                    }

                    actions.Add(new RunActionRequest(reader.GetInt32(0), action, reader.GetString(2),
                        reader.GetFieldValue<DateTimeOffset>(3)));
                    if (kind == StepKind.End && reader.GetInt32(0) == step.ToSeq)
                    {
                        endRunHash = reader.GetString(2);
                    }
                }
            }
        }

        var request = new StepRequest(1, step.RunId.ToString("D"), step.StructureId, step.CharacterIds, seeds, step.FromSeq,
            step.ToSeq, kind, startSnapshot, startHash, actions, endRunHash, cardPool);
        return new StepInput(JsonSerializer.Serialize(request, RpgJson.Options), battles);
    }

    /// <summary>
    /// The battles of a step: the sessions of its battle actions (<c>FromSeq</c> exclusive, <c>ToSeq</c> inclusive), whose verdicts
    /// a step verdict writes. Read when the verdict is applied (spec economy-split E5), not when the input was built.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, BattleRow>> LoadBattlesAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, StepRow step, CancellationToken ct)
    {
        var battles = new Dictionary<string, BattleRow>();
        await using var select = new NpgsqlCommand(
            """
            SELECT b.battle_id, b.run_seq, b.status, b.ruleset_version, b.conditions::text, b.action_log::text, b.submitted_at, b.attempts
            FROM battle_sessions b WHERE b.run_id = $1 AND b.run_seq > $2 AND b.run_seq <= $3 ORDER BY b.run_seq
            """, connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = step.RunId });
        select.Parameters.Add(new NpgsqlParameter { Value = step.FromSeq });
        select.Parameters.Add(new NpgsqlParameter { Value = step.ToSeq });
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            battles[reader.GetString(0)] = new BattleRow(reader.GetString(0), step.RunId, reader.GetInt32(1), step.PlayerId,
                reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetFieldValue<DateTimeOffset>(6), reader.GetInt32(7));
        }

        return battles;
    }

    /// <summary>
    /// The verdict, the battles' verdicts and the aggregator's decision, inside the caller's
    /// transaction (spec economy-split E5: Runs' verdict consumer, one transaction per result). <see cref="StepCommit.Committed"/>
    /// false: the guarded update found the step decided; nothing was written and the caller rolls back.
    /// The step's attempts are not counted here: Runs counts one each time it serves the step's input.
    /// </summary>
    public static async Task<StepCommit> CommitInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StepRow step,
        StepVerdict verdict, RunVerifyOptions verify, DateTimeOffset now, CancellationToken ct)
    {
        // The run row first, as the uploads and rollbacks do (they lock runs and then touch the steps): the same order on both
        // sides is what keeps the two from deadlocking.
        await using (var lockRun = new NpgsqlCommand("SELECT 1 FROM runs WHERE run_id = $1 FOR UPDATE", connection, transaction))
        {
            lockRun.Parameters.Add(new NpgsqlParameter { Value = step.RunId });
            await lockRun.ExecuteScalarAsync(ct);
        }

        var verified = verdict.Status == ReplayVerdict.Verified;
        // Spec hash-id-lists H12: a replay step's end snapshot is kept beside the claim it verified (run_actions.verified_snapshot),
        // not in the stored verdict; genesis keeps its own in runs.genesis_snapshot as before.
        var endSnapshot = step.Kind != "genesis" ? verdict.EndSnapshot : null;
        var stored = endSnapshot is null ? verdict : verdict with { EndSnapshot = null };
        await using (var update = new NpgsqlCommand(
            """
            UPDATE run_steps
            SET status = $4, verdict = $5, start_hash = $6, end_hash = $7, verified_at = $8
            WHERE run_id = $1 AND epoch = $2 AND step_no = $3 AND status = 'Pending'
            """, connection, transaction))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = step.RunId });
            update.Parameters.Add(new NpgsqlParameter { Value = step.Epoch });
            update.Parameters.Add(new NpgsqlParameter { Value = step.StepNo });
            update.Parameters.Add(new NpgsqlParameter { Value = verified ? "Verified" : "Rejected" });
            update.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Jsonb, Value = JsonSerializer.Serialize(stored, RpgJson.Options),
            });
            update.Parameters.Add(new NpgsqlParameter { Value = (object?)NullIfEmpty(verdict.StartHash) ?? DBNull.Value });
            update.Parameters.Add(new NpgsqlParameter { Value = (object?)NullIfEmpty(verdict.EndHash) ?? DBNull.Value });
            update.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
            if (await update.ExecuteNonQueryAsync(ct) != 1)
            {
                return new StepCommit(false, null, []);
            }
        }

        if (step.Kind == "genesis" && verified && verdict.EndSnapshot is { } snapshot)
        {
            await using var genesis = new NpgsqlCommand(
                "UPDATE runs SET genesis_hash = $2, genesis_snapshot = $3 WHERE run_id = $1 AND genesis_hash IS NULL",
                connection, transaction);
            genesis.Parameters.Add(new NpgsqlParameter { Value = step.RunId });
            genesis.Parameters.Add(new NpgsqlParameter { Value = verdict.EndHash });
            genesis.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = snapshot.GetRawText() });
            await genesis.ExecuteNonQueryAsync(ct);
        }

        if (verified && endSnapshot is { } reached)
        {
            // Only where the claim's hash is the one the replay reached (the step's own end), so it can never land on another state.
            await using var keep = new NpgsqlCommand(
                "UPDATE run_actions SET verified_snapshot = $4 WHERE run_id = $1 AND seq = $2 AND state_hash = $3",
                connection, transaction);
            keep.Parameters.Add(new NpgsqlParameter { Value = step.RunId });
            keep.Parameters.Add(new NpgsqlParameter { Value = step.ToSeq });
            keep.Parameters.Add(new NpgsqlParameter { Value = verdict.EndHash });
            keep.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = reached.GetRawText() });
            await keep.ExecuteNonQueryAsync(ct);
        }

        var battles = await LoadBattlesAsync(connection, transaction, step, ct);
        var decided = new List<BattleRow>();
        foreach (var result in verdict.Battles)
        {
            if (!battles.TryGetValue(result.BattleId, out var row))
            {
                continue;
            }

            var battleVerdict = new BattleVerdict(result.Verdict, result.ErrorCode, result.Error, result.Mismatch, result.Outcome,
                result.Turns, result.FinalStateHash, verdict.VerifierRulesetVersion, result.EngineVersion, now, result.Facts);
            if ((await BattleVerdicts.CommitInTransactionAsync(connection, transaction, row, battleVerdict, now, ct)).Committed)
            {
                decided.Add(row);
            }
        }

        var aggregate = await RunAggregator.RunAsync(connection, transaction, step.RunId, verify, now, ct);
        return new StepCommit(true, aggregate, decided);
    }

    /// <summary>
    /// Whether step 1 should keep waiting for the start snapshot: the genesis step is Pending and not dead-lettered, or
    /// the snapshot has arrived since step 1 looked (genesis committed in between: retry at once). False when genesis is
    /// dead-lettered, or done (Verified, Rejected or Voided) without the snapshot being there.
    /// </summary>
    public async Task<bool> GenesisCanStillCompleteAsync(Guid runId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT EXISTS (SELECT 1 FROM run_steps
                           WHERE run_id = $1 AND kind = 'genesis' AND status = 'Pending' AND dead_lettered_at IS NULL)
                OR EXISTS (SELECT 1 FROM runs WHERE run_id = $1 AND genesis_snapshot IS NOT NULL)
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = runId });
        return await command.ExecuteScalarAsync(ct) is true;
    }

    /// <summary>
    /// Counts one attempt: Runs served the step's input to a worker (spec economy-split 2.1). Returns the attempts so far (0 when
    /// the step is no longer Pending).
    /// </summary>
    public async Task<int> RecordAttemptAsync(Guid runId, int epoch, int stepNo, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE run_steps SET attempts = attempts + 1
            WHERE run_id = $1 AND epoch = $2 AND step_no = $3 AND status = 'Pending' RETURNING attempts
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = runId });
        command.Parameters.Add(new NpgsqlParameter { Value = epoch });
        command.Parameters.Add(new NpgsqlParameter { Value = stepNo });
        return await command.ExecuteScalarAsync(ct) is int attempts ? attempts : 0;
    }

    /// <summary>
    /// Marks the step dead-lettered: it stays Pending, the gate holds, a human requeues (spec run-verify 4 F8). Since spec
    /// economy-split it is written by Runs, from the worker's dead-letter result. True when the step was Pending and not
    /// dead-lettered yet (a second copy keeps the first mark and its reason).
    /// </summary>
    public async Task<bool> DeadLetterAsync(Guid runId, int epoch, int stepNo, string reason, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await DeadLetterAsync(connection, null, runId, epoch, stepNo, reason, now, ct);
    }

    /// <summary>The same, on the caller's connection and transaction. With <paramref name="requeueGen"/> (a worker's result)
    /// only while the step is still at that generation: a result older than the step's last redrive marks nothing.</summary>
    public static async Task<bool> DeadLetterAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid runId,
        int epoch, int stepNo, string reason, DateTimeOffset now, CancellationToken ct, int? requeueGen = null)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE run_steps SET dead_lettered_at = $4, dead_letter_reason = $5
            WHERE run_id = $1 AND epoch = $2 AND step_no = $3 AND status = 'Pending' AND dead_lettered_at IS NULL
              AND ($6::int IS NULL OR requeue_gen = $6)
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = runId });
        command.Parameters.Add(new NpgsqlParameter { Value = epoch });
        command.Parameters.Add(new NpgsqlParameter { Value = stepNo });
        command.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
        command.Parameters.Add(new NpgsqlParameter { Value = reason });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Integer, Value = (object?)requeueGen ?? DBNull.Value });
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>A step the run no longer needs (abandoned before it ran, or the run ended): no Godot run, no verdict.</summary>
    public async Task VoidAsync(Guid runId, int epoch, int stepNo, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE run_steps SET status = 'Voided' WHERE run_id = $1 AND epoch = $2 AND step_no = $3 AND status = 'Pending'");
        command.Parameters.Add(new NpgsqlParameter { Value = runId });
        command.Parameters.Add(new NpgsqlParameter { Value = epoch });
        command.Parameters.Add(new NpgsqlParameter { Value = stepNo });
        await command.ExecuteNonQueryAsync(ct);
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
