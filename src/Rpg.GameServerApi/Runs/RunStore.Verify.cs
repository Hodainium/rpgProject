using System.Text.Json;
using Npgsql;
using Rpg.Contracts.Runs;

namespace Rpg.GameServerApi.Runs;

/// <summary>Spec battle-verify 5: the gauge query on <c>battle_sessions</c>. (The sweeper left with the outbox, spec settlement-outbox 2.1.)</summary>
public sealed partial class RunStore
{
    /// <summary>Submitted, not dead-lettered sessions: how many, and when the oldest was submitted.</summary>
    public async Task<(long Count, DateTimeOffset? Oldest)> UnverifiedAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand(
            """
            SELECT count(*), min(b.submitted_at) FROM battle_sessions b
            WHERE b.status = 'Submitted' AND b.dead_lettered_at IS NULL
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
    }

    /// <summary>Steps not yet decided and not dead-lettered: how many, and when the oldest was created (spec run-verify 5).</summary>
    public async Task<(long Count, DateTimeOffset? Oldest)> PendingStepsAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand(
            "SELECT count(*), min(created_at) FROM run_steps WHERE status = 'Pending' AND dead_lettered_at IS NULL");
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
    }

    /// <summary>
    /// Undecided steps that are dead-lettered (Pending with <c>dead_lettered_at</c> set), for <c>rpg_verify_dlq_messages</c>
    /// (review, user 2026-12-06): what an operator still has to redrive, whoever dead-lettered it (a worker's result, or Runs
    /// itself: input_error, genesis_missing). The topic's offsets counted transaction markers and redriven messages too.
    /// Only what <c>POST /api/v1/admin/steps/redrive</c> can send back: the current epoch of an Active or Verifying run (an
    /// ended run's or an old epoch's dead letter would otherwise hold the gauge above 0 for ever).
    /// </summary>
    public async Task<long> DeadLetteredStepsAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand(
            """
            SELECT count(*) FROM run_steps s JOIN runs r ON r.run_id = s.run_id
            WHERE s.status = 'Pending' AND s.dead_lettered_at IS NOT NULL AND s.epoch = r.epoch
              AND r.status IN ('Active', 'Verifying')
            """);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }

    /// <summary>
    /// Spec economy-split F26: ended runs (Lost or Abandoned) with no final fact whose current epoch has a step dead-lettered
    /// for good: no redrive can decide them (the dead-letter gauge counts only runs still in play), so only the operator reject
    /// gives them their one final fact (E19). Ends are <c>COALESCE(ended_at, started_at)</c>.
    /// </summary>
    private const string AwaitingFinalFactWhere =
        """
        FROM runs r
        JOIN LATERAL (SELECT s.step_no, s.dead_letter_reason, s.dead_lettered_at FROM run_steps s
                      WHERE s.run_id = r.run_id AND s.epoch = r.epoch AND s.status = 'Pending' AND s.dead_lettered_at IS NOT NULL
                      ORDER BY s.step_no LIMIT 1) d ON true
        WHERE r.status IN ('Lost', 'Abandoned') AND r.final_fact IS NULL
        """;

    /// <summary>How many runs wait for the operator reject (<c>rpg_runs_awaiting_final_fact</c>).</summary>
    public async Task<long> AwaitingFinalFactCountAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand("SELECT count(*) " + AwaitingFinalFactWhere);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }

    /// <summary>The runs that wait for the operator reject, oldest end first, after the cursor, at most <paramref name="limit"/>.</summary>
    public async Task<IReadOnlyList<RunAwaitingFinalFact>> AwaitingFinalFactAsync(int limit,
        (DateTimeOffset EndedAt, Guid RunId)? after, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand(
            "SELECT r.run_id, r.player_id, r.status, COALESCE(r.ended_at, r.started_at) AS ended, r.epoch, d.step_no, " +
            "d.dead_letter_reason, d.dead_lettered_at " + AwaitingFinalFactWhere +
            """
             AND ($1::timestamptz IS NULL OR (COALESCE(r.ended_at, r.started_at), r.run_id) > ($1, $2))
            ORDER BY ended, r.run_id LIMIT $3
            """);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz,
            Value = after is { } a ? a.EndedAt.UtcDateTime : DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid,
            Value = after is { } b ? b.RunId : DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = limit });
        var runs = new List<RunAwaitingFinalFact>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            runs.Add(new RunAwaitingFinalFact(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                reader.GetFieldValue<DateTimeOffset>(3), reader.GetInt32(4), reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetFieldValue<DateTimeOffset>(7)));
        }

        return runs;
    }

    /// <summary>Rows parked by Runs' two consumers: verification results (<c>parked_verdicts</c>) and payout facts
    /// (<c>economy_parked_events</c>, spec economy-split E3), for the parked gauges and their alerts.</summary>
    public async Task<(long Verdicts, long Payouts)> ParkedAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand(
            "SELECT (SELECT count(*) FROM parked_verdicts), (SELECT count(*) FROM economy_parked_events)");
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>The verified digest of a floor (spec run-verify 2.7) and the run's owner; null until the floor's digest is written.</summary>
    public async Task<(Guid PlayerId, FloorDigestResponse Digest)?> FloorDigestAsync(Guid runId, int floor, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand(
            """
            SELECT r.player_id, f.digest::text, f.verified_at
            FROM run_floors f JOIN runs r ON r.run_id = f.run_id
            WHERE f.run_id = $1 AND f.floor = $2 AND f.digest IS NOT NULL
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = runId });
        command.Parameters.Add(new NpgsqlParameter { Value = floor });
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return (reader.GetGuid(0), new FloorDigestResponse(runId.ToString("D"), floor,
            reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2), Parse(reader.GetString(1))));
    }

    /// <summary>The run's steps, newest epoch first (Development endpoint, tests and e2e), and the run's owner.</summary>
    public async Task<(Guid PlayerId, IReadOnlyList<RunStepDto> Steps)?> StepsAsync(Guid runId, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var owner = dataSource.CreateCommand("SELECT player_id FROM runs WHERE run_id = $1");
        owner.Parameters.Add(new NpgsqlParameter { Value = runId });
        if (await owner.ExecuteScalarAsync(ct) is not Guid playerId)
        {
            return null;
        }

        await using var command = dataSource.CreateCommand(
            """
            SELECT epoch, step_no, from_seq, to_seq, kind, status, verdict #>> '{mismatch,reason}'
            FROM run_steps WHERE run_id = $1 ORDER BY epoch, step_no
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = runId });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var steps = new List<RunStepDto>();
        while (await reader.ReadAsync(ct))
        {
            steps.Add(new RunStepDto(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
                Enum.Parse<StepKind>(reader.GetString(4), ignoreCase: true), Enum.Parse<StepStatus>(reader.GetString(5)),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        return (playerId, steps);
    }
}

/// <summary>A run that waits for the operator reject (spec economy-split F26): its oldest step dead-lettered for good.</summary>
public sealed record RunAwaitingFinalFact(Guid RunId, Guid PlayerId, string Status, DateTimeOffset EndedAt, int Epoch, int StepNo,
    string? DeadLetterReason, DateTimeOffset DeadLetteredAt);
