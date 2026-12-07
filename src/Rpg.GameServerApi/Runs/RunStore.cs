using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.Economy;
using Rpg.Economy.Cards;
using Rpg.GameServerApi.Cards;
using Rpg.GameServerApi.Auth;
using Rpg.GameServerApi.Migrations;
using Rpg.Verification;
using Rpg.Hosting.Facts;

namespace Rpg.GameServerApi.Runs;

/// <summary>A run as stored, with its owner (the summary DTO has no owner, so ownership checks need this).</summary>
public sealed record StoredRun(Guid PlayerId, RunSummaryResponse Summary);

public enum StartOutcome { Created, AbandonedPrevious, PreviousVerifying, CharacterLocked, SessionReplaced }

/// <param name="CurrentSession">On <see cref="StartOutcome.SessionReplaced"/>: the player's current account session.</param>
public sealed record StartResult(StartOutcome Outcome, Guid RunId, long FloorSeed, DateTimeOffset StartedAt,
    Guid? AbandonedRunId, RunPool? Pool = null, string? Detail = null, long? CurrentSession = null);

public enum AbandonOutcome { Abandoned, AlreadyAbandoned, NotFound, NotActive, Verifying, SessionReplaced }

/// <summary>An abandon's outcome; CurrentSession is the player's current account session on <see cref="AbandonOutcome.SessionReplaced"/>.</summary>
public sealed record AbandonResult(AbandonOutcome Outcome, long? CurrentSession = null, string? Detail = null);

public enum FloorOutcome { Issued, Repeated, NotFound, NotActive, NotReachable, UploadIncomplete, Unverified, RolledBack }

/// <param name="LastSeq">For <see cref="FloorOutcome.UploadIncomplete"/>: the last stored seq.</param>
/// <param name="Epoch">For <see cref="FloorOutcome.RolledBack"/>: the run's epoch now; with the verified prefix and the reason (spec run-verify 2.4).</param>
public sealed record FloorResult(FloorOutcome Outcome, long FloorSeed = 0, int LastSeq = 0, int Epoch = 0, int VerifiedSeq = 0,
    string? Reason = null);

/// <summary>
/// Postgres access for runs (spec server-authority 2.1, 3.4). Every write is one transaction that locks what it
/// changes (the player row for a run start, the run row for the stairs), so ordering never depends on Redis.
/// </summary>
public sealed partial class RunStore(NpgsqlDataSource dataSource, MigrationRunner migrations, FloorSeeds seeds,
    IOptions<RunVerifyOptions> verify, IOptions<CardOptions> cardOptions)
{
    private const string SummaryColumns =
        "run_id, player_id, status, current_floor, last_seq, ruleset_version, started_at, ended_at, epoch, verified_seq";

    /// <summary>
    /// Starts a run: abandons the player's Active run (a Verifying one can't be: <see cref="StartOutcome.PreviousVerifying"/>,
    /// nothing written), inserts the run and its floor 0 seed.
    /// </summary>
    public async Task<StartResult> StartAsync(Player player, RunStartRequest request, DateTimeOffset now,
        CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        using var factTally = FactTally.Begin();
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // Spec card-collection 3.3: the account lock first (before the player row lock below), so a dust that races this start
        // either lands before the pool is read or after the run exists, and never in between.
        await Execute(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", ct,
            "acct:" + player.Id.ToString("D"));
        await Execute(connection, transaction,
            "INSERT INTO players (player_id, display_name, created_at) VALUES ($1, $2, $3) ON CONFLICT (player_id) DO NOTHING",
            ct, player.Id, player.Name, now);
        // Serializes concurrent starts of one player, so the one_active_run index is never what decides.
        await Execute(connection, transaction, "SELECT 1 FROM players WHERE player_id = $1 FOR UPDATE", ct, player.Id);

        // Spec account-session 2.2: a run start abandons the active run, so it is fenced like the abandon (session only), under
        // the account lock and before anything changes.
        if (await CardStore.CheckFenceAsync(connection, transaction, player.Id, new AccountFence(request.Session!.Value, null), ct)
            is { } fenced)
        {
            return new StartResult(StartOutcome.SessionReplaced, Guid.Empty, 0, now, null, null, fenced.Detail, fenced.Current);
        }

        Guid? abandoned = null;
        await using (var active = Command(connection, transaction,
                         "SELECT run_id, status FROM runs WHERE player_id = $1 AND status IN ('Active', 'Verifying')",
                         player.Id))
        await using (var reader = await active.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                if (reader.GetString(1) == nameof(RunStatus.Verifying))
                {
                    return new StartResult(StartOutcome.PreviousVerifying, reader.GetGuid(0), 0, now, null);
                }

                abandoned = reader.GetGuid(0);
            }
        }

        // Spec card-collection 2.5: the party must be unlocked characters and the item pool is fixed now.
        RunPool? pool = null;
        if (cardOptions.Value.Enabled)
        {
            var snapshot = await CardStore.SnapshotForRunAsync(connection, transaction, player.Id, request.CharacterIds, ct);
            if (snapshot.Problem is { } locked)
            {
                return new StartResult(StartOutcome.CharacterLocked, Guid.Empty, 0, now, null, null, locked.Detail);
            }

            pool = snapshot.Value;
        }

        if (abandoned is { } previous)
        {
            // Only a run still Active: the select above does not lock the run row, so the verifier may have ended it Rejected
            // in between (game-analytics review: a rejected run must never become Abandoned, let alone a verified one, I3).
            await using var abandon = Command(connection, transaction,
                "UPDATE runs SET status = $2, ended_at = $3 WHERE run_id = $1 AND status = 'Active'",
                previous, nameof(RunStatus.Abandoned), now);
            if (await abandon.ExecuteNonQueryAsync(ct) == 0)
            {
                // Ended in between. A win now waiting for its verdict still holds the player's one active run: answered as
                // the select above would have (nothing written); a Rejected or Lost run is simply not abandoned.
                await using var stillThere = Command(connection, transaction, "SELECT status FROM runs WHERE run_id = $1", previous);
                if (await stillThere.ExecuteScalarAsync(ct) as string == nameof(RunStatus.Verifying))
                {
                    return new StartResult(StartOutcome.PreviousVerifying, previous, 0, now, null);
                }

                abandoned = null;
            }
        }

        var runId = Guid.CreateVersion7(now);
        var floorSeed = seeds.Derive(runId, 0);
        await Execute(connection, transaction,
            """
            INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, started_at,
                              card_pool, unlocked_characters)
            VALUES ($1, $2, $3, $4, $5, $6, clock_timestamp(), $7, $8)
            """,
            ct, runId, player.Id, request.RulesetVersion, request.RunStructureId, request.CharacterIds.ToArray(),
            nameof(RunStatus.Active),
            new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb, Value = pool is null ? DBNull.Value : JsonSerializer.Serialize(pool.CardPool, RpgJson.Options) },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb, Value = pool is null ? DBNull.Value : JsonSerializer.Serialize(pool.UnlockedCharacterIds, RpgJson.Options) });
        await Execute(connection, transaction,
            "INSERT INTO run_floors (run_id, floor, floor_seed, issued_at) VALUES ($1, 0, $2, $3)",
            ct, runId, floorSeed, now);
        // Spec run-verify 2.0: the genesis step (step 0, the start state the server will rebuild) and its job, outbox only.
        await Execute(connection, transaction,
            """
            INSERT INTO run_steps (run_id, epoch, step_no, from_seq, to_seq, kind, status, created_at)
            VALUES ($1, 0, 0, 0, 1, 'genesis', 'Pending', $2)
            """, ct, runId, now);
        await InsertStepJobAsync(connection, transaction, runId, 0, 0, request.RulesetVersion, now, ct);
        // Spec game-analytics G10: the previous run's end (its verified fact too, should it be complete), then the start. Both
        // are keyed by the player, so the relay publishes them in this order.
        if (abandoned is { } ended)
        {
            await RunFacts.RunEndedAsync(connection, transaction, ended, now, ct);
            await RunFacts.RunVerifiedIfCompleteAsync(connection, transaction, ended, now, ct);
        }

        var started = (await RunFacts.ReadRunAsync(connection, transaction, runId, ct))!;
        await RunFacts.RunStartedAsync(connection, transaction, player.Id, runId,
            new RunStarted(request.RulesetVersion, request.RunStructureId, request.CharacterIds, started.StartedAt), now, ct);

        await transaction.CommitAsync(ct);
        factTally.Commit();   // the fact counters, now the transaction committed

        return new StartResult(abandoned is null ? StartOutcome.Created : StartOutcome.AbandonedPrevious, runId,
            floorSeed, now, abandoned, pool);
    }

    /// <summary>
    /// Cancels the player's Active run (spec card-collection 2.3): the path the dust pop-up offers. The same Abandoned status
    /// that "start a new run" gives the previous one. A run waiting for its verdict can't be cancelled.
    /// </summary>
    public async Task<AbandonResult> AbandonAsync(Guid playerId, Guid runId, long session, DateTimeOffset now, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        using var factTally = FactTally.Begin();
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // The account lock first, as the dust and the run start take it: a dust sees the run either Active or gone.
        await Execute(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", ct,
            "acct:" + playerId.ToString("D"));
        string status;
        await using (var select = Command(connection, transaction,
                         "SELECT status FROM runs WHERE run_id = $1 AND player_id = $2 FOR UPDATE", runId, playerId))
        {
            if (await select.ExecuteScalarAsync(ct) is not string found)
            {
                return new AbandonResult(AbandonOutcome.NotFound);
            }

            status = found;
        }

        if (status == nameof(RunStatus.Abandoned))
        {
            // A retried cancel (the first 204 was lost) is a success, not a second run end, whatever the session now: it changes
            // nothing, like the replay of a committed account action (spec account-session 2.2, step 2).
            return new AbandonResult(AbandonOutcome.AlreadyAbandoned);
        }

        // Spec account-session 2.2: fenced by the account session (no version: a cancel is not a decision on the account's
        // contents), under the lock and before anything changes, so a stale device never cancels a run.
        if (await CardStore.CheckFenceAsync(connection, transaction, playerId, new AccountFence(session, null), ct) is { } fenced)
        {
            return new AbandonResult(AbandonOutcome.SessionReplaced, fenced.Current, fenced.Detail);
        }

        if (status == nameof(RunStatus.Verifying))
        {
            return new AbandonResult(AbandonOutcome.Verifying);
        }

        if (status != nameof(RunStatus.Active))
        {
            return new AbandonResult(AbandonOutcome.NotActive);
        }

        await Execute(connection, transaction, "UPDATE runs SET status = $2, ended_at = $3 WHERE run_id = $1", ct,
            runId, nameof(RunStatus.Abandoned), now);
        await RunFacts.RunEndedAsync(connection, transaction, runId, now, ct);
        await RunFacts.RunVerifiedIfCompleteAsync(connection, transaction, runId, now, ct);
        await transaction.CommitAsync(ct);
        factTally.Commit();   // the fact counters, now the transaction committed
        return new AbandonResult(AbandonOutcome.Abandoned);
    }

    /// <summary>
    /// The stairs (2.1): the current floor again returns its stored seed; the next floor is issued and becomes current
    /// once the floor's log is in (Part B: <paramref name="afterSeq"/> must be the last stored seq, else
    /// <see cref="FloorOutcome.UploadIncomplete"/>); anything else is not reachable. Another player's run is
    /// <see cref="FloorOutcome.NotFound"/>.
    /// </summary>
    public async Task<FloorResult> IssueFloorAsync(Guid playerId, Guid runId, int floor, int? afterSeq, int epoch,
        DateTimeOffset now, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        string status;
        int currentFloor;
        int lastSeq, runEpoch, verifiedSeq;
        string? rollbackReason;
        await using (var select = Command(connection, transaction,
                         "SELECT status, current_floor, last_seq, epoch, verified_seq, rollback_reason FROM runs WHERE run_id = $1 AND player_id = $2 FOR UPDATE",
                         runId, playerId))
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return new FloorResult(FloorOutcome.NotFound);
            }

            status = reader.GetString(0);
            currentFloor = reader.GetInt32(1);
            lastSeq = reader.GetInt32(2);
            runEpoch = reader.GetInt32(3);
            verifiedSeq = reader.GetInt32(4);
            rollbackReason = reader.IsDBNull(5) ? null : reader.GetString(5);
        }

        if (epoch != runEpoch)
        {
            return new FloorResult(FloorOutcome.RolledBack, Epoch: runEpoch, VerifiedSeq: verifiedSeq, Reason: rollbackReason);
        }

        if (status != nameof(RunStatus.Active))
        {
            return new FloorResult(FloorOutcome.NotActive);
        }

        if (floor == currentFloor)
        {
            await using var stored = Command(connection, transaction,
                "SELECT floor_seed FROM run_floors WHERE run_id = $1 AND floor = $2", runId, floor);
            return new FloorResult(FloorOutcome.Repeated, (long)(await stored.ExecuteScalarAsync(ct))!);
        }

        if (floor != currentFloor + 1)
        {
            return new FloorResult(FloorOutcome.NotReachable);
        }

        if (afterSeq != lastSeq)
        {
            return new FloorResult(FloorOutcome.UploadIncomplete, LastSeq: lastSeq);
        }

        // Spec run-verify 2.6: the floor just played must itself be verified before the next seed is issued.
        await using var gate = Command(connection, transaction,
            "SELECT verified_at IS NOT NULL FROM run_floors WHERE run_id = $1 AND floor = $2", runId, currentFloor);
        if (await gate.ExecuteScalarAsync(ct) is not true)
        {
            return new FloorResult(FloorOutcome.Unverified, LastSeq: lastSeq, VerifiedSeq: verifiedSeq);
        }

        var floorSeed = seeds.Derive(runId, floor);
        // After a rollback the seed of this floor may be stored already (the same floor, the same seed).
        await Execute(connection, transaction,
            "INSERT INTO run_floors (run_id, floor, floor_seed, issued_at) VALUES ($1, $2, $3, $4) ON CONFLICT (run_id, floor) DO NOTHING",
            ct, runId, floor, floorSeed, now);
        await Execute(connection, transaction, "UPDATE runs SET current_floor = $2 WHERE run_id = $1", ct, runId, floor);
        await transaction.CommitAsync(ct);
        return new FloorResult(FloorOutcome.Issued, floorSeed);
    }

    public async Task<StoredRun?> GetAsync(Guid runId, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand($"SELECT {SummaryColumns} FROM runs WHERE run_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = runId });
        return await ReadOneAsync(command, ct);
    }

    /// <summary>The player's Active or Verifying run, if any.</summary>
    public async Task<StoredRun?> GetCurrentAsync(Guid playerId, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand(
            $"SELECT {SummaryColumns} FROM runs WHERE player_id = $1 AND status IN ('Active', 'Verifying')");
        command.Parameters.Add(new NpgsqlParameter { Value = playerId });
        return await ReadOneAsync(command, ct);
    }

    /// <summary>Spec player-auth 5: the player rows (accounts that reached the game).</summary>
    public async Task<long> CountPlayersAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand("SELECT count(*) FROM players");
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    /// <summary>Runs with status Active, for the rpg_runs_in_progress gauge.</summary>
    public async Task<long> CountActiveAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand("SELECT count(*) FROM runs WHERE status = 'Active'");
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task<StoredRun?> ReadOneAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new StoredRun(reader.GetGuid(1), new RunSummaryResponse(
            reader.GetGuid(0).ToString("D"),
            Enum.Parse<RunStatus>(reader.GetString(2)),
            reader.GetInt32(3),
            reader.GetInt32(4),
            reader.GetString(5),
            reader.GetFieldValue<DateTimeOffset>(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
            reader.GetInt32(8), reader.GetInt32(9)));
    }

    /// <summary>The step job as an outbox row (spec run-verify 2.1): written in the transaction that created the step (or
    /// that wrote it again: the stale-step sweeper with the step's generation, a redrive with its new one).</summary>
    internal static Task InsertStepJobAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId, int epoch,
        int stepNo, string ruleset, DateTimeOffset now, CancellationToken ct, int requeueGen = 0)
    {
        var job = new VerifyStepJob(runId, epoch, stepNo, ruleset, now, requeueGen);
        return OutboxWriter.InsertAsync(connection, transaction,
            new OutboxMessage(Guid.NewGuid(), OutboxDestination.Kafka, VerifyTopics.Steps,
                $"{runId:D}/{epoch}/{stepNo}", nameof(VerifyStepJob), JsonSerializer.Serialize(job, RpgJson.Options)), ct);
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(value as NpgsqlParameter ?? new NpgsqlParameter { Value = value });
        }

        return command;
    }

    private static async Task Execute(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        CancellationToken ct, params object[] values)
    {
        await using var command = Command(connection, transaction, sql, values);
        await command.ExecuteNonQueryAsync(ct);
    }
}
