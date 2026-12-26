using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Tests.Infrastructure;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec run-verify sections 2.0, 2.1, 2.6, 2.7 and 4 (F10 to F12, F19, F23 to F25), the API half: the genesis step at run
/// start, a step and its job per checkpoint (and no per-battle job), the epoch, the stairs gate, resume from the server's
/// own start, and the floor read model. The worker half (verdicts, the aggregator, gems) is StepProcessorTests.
/// </summary>
[Collection(StackCollection.Name)]
public class RunVerifyTests(StackFixture stack)
{
    private static readonly RunStartRequest Start =
        new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"], Session: null);   // the session is added per call (AccountTestExtensions.StartFencedRunAsync)

    private static readonly Dictionary<string, string?> Quiet = new() { ["Monitors:Interval"] = "01:00:00", ["Outbox:Enabled"] = "false" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<List<string>> RowsAsync(ApiFactory factory, string sql) => ListAsync(factory, sql);

    private static async Task<List<string>> ListAsync(ApiFactory factory, string sql)
    {
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetValue(0).ToString()!);
        }

        return rows;
    }

    // ---- 2.0: the genesis step -----------------------------------------------------------------------------------

    [Fact]
    public async Task Start_WritesTheGenesisStepAndItsJob_InTheStartTransaction()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");

        var run = await client.StartFencedRunAsync(Start, Ct);

        Assert.Equal(["0:0:1:genesis:Pending"], await RowsAsync(factory,
            $"SELECT epoch || ':' || from_seq || ':' || to_seq || ':' || kind || ':' || status FROM run_steps WHERE run_id = '{run.RunId}'"));
        var key = $"{run.RunId}/0/0";
        Assert.Equal(["kafka:verify.steps:VerifyStepJob"], await RowsAsync(factory,
            $"SELECT destination || ':' || topic || ':' || type FROM outbox WHERE key = '{key}'"));
        var job = JsonSerializer.Deserialize<VerifyStepJob>(
            (await RowsAsync(factory, $"SELECT payload::text FROM outbox WHERE key = '{key}'")).Single(), RpgJson.Options)!;
        Assert.Equal((Guid.Parse(run.RunId), 0, 0, ApiFactory.TestRuleset), (job.RunId, job.Epoch, job.StepNo, job.RulesetVersion));
    }

    /// <summary>
    /// rpg_genesis_claims_total counts the client's seq 1 once, when it arrives; a later upload with a death's `end` is not a
    /// genesis claim (review fix 2026-12-05).
    /// </summary>
    [Fact]
    public async Task GenesisClaims_CountSeq1Once_NotADeathsEnd()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start()), Ct);
        var death = await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Room(2),
            new RunActionRequest(3, new RunAction(RunActionTypes.End, 0), "h3", RunLog.PlayedAt)), Ct);

        Assert.Equal(3, death.LastSeq);
        Assert.Equal(RunStatus.Lost, (await client.GetRunAsync(run.RunId, Ct)).Status);
        var metrics = await PollMetricsAsync(factory, text => text.Contains("rpg_genesis_claims_total{"));
        var claims = metrics.Split('\n')
            .Where(line => line.StartsWith("rpg_genesis_claims_total{", StringComparison.Ordinal))
            .Sum(line => double.Parse(line[(line.LastIndexOf('}') + 1)..].Trim().Split(' ')[0],
                System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(1d, claims);
    }

    /// <summary>
    /// Spec run-verify 2.6 (user, 2026-12-05): a death's end, queued with the actions and without a snapshot, closes a final
    /// segment step from the last checkpoint through it, with its job, in the upload's transaction.
    /// </summary>
    [Fact]
    public async Task AQueuedEndWithoutASnapshot_ClosesAFinalSegmentStep()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2),
            new RunActionRequest(3, new RunAction(RunActionTypes.End, 0), "h3", RunLog.PlayedAt)), Ct);

        Assert.Equal(["0:1:3:segment:Pending"], await RowsAsync(factory,
            $"SELECT epoch || ':' || from_seq || ':' || to_seq || ':' || kind || ':' || status FROM run_steps WHERE run_id = '{run.RunId}' AND kind <> 'genesis'"));
        Assert.Equal(["kafka:verify.steps:VerifyStepJob"], await RowsAsync(factory,
            $"SELECT destination || ':' || topic || ':' || type FROM outbox WHERE key = '{run.RunId}/0/1'"));
    }

    [Fact]
    public async Task Start_ABrokerThatIsDown_StillStartsTheRun_TheJobWaitsInTheOutbox()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?>(Quiet)
        {
            ["Kafka:BootstrapServers"] = "127.0.0.1:1",
        });
        var client = await ClientAsync(factory, "alice");

        var run = await client.StartFencedRunAsync(Start, Ct);

        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM outbox WHERE key = '{run.RunId}/0/0' AND published_at IS NULL"));   // F24: nothing needs the broker
    }

    [Fact]
    public async Task TheRelay_PublishesTheGenesisJobToVerifySteps()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        using var probe = KafkaProbe.For(factory);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        await factory.KafkaReadyAsync();
        // The genesis job, and the run's RunStarted fact on run.facts (spec game-analytics G10), keyed apart.
        Assert.Equal(2, await factory.Services.GetRequiredService<Rpg.Hosting.Outbox.OutboxRelay>().RunOnceAsync(Ct));
        var message = Assert.Single(probe.Read());

        Assert.Equal((Guid.Parse(run.RunId), 0, 0), (message.Job!.RunId, message.Job.Epoch, message.Job.StepNo));
        Assert.Equal((0, $"{run.RunId}:0"), (message.Attempt, message.Key));
    }

    // ---- 2.1: steps from uploads ------------------------------------------------------------------------------------

    [Fact]
    public async Task Upload_MakesAStepAndAJobPerCheckpoint_AfterSeqOne_AndNoPerBattleJob()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.Battle(run.RunId, 3),
            RunLog.Room(4), RunLog.NextFloor(5)), Ct);

        Assert.Equal(["0:0:1:genesis", "1:1:3:battle", "2:3:5:segment"], await RowsAsync(factory,
            $"SELECT step_no || ':' || from_seq || ':' || to_seq || ':' || kind FROM run_steps WHERE run_id = '{run.RunId}' ORDER BY step_no"));
        Assert.Equal(3L, await ScalarAsync(factory, $"SELECT count(*) FROM outbox WHERE type = 'VerifyStepJob' AND key LIKE '{run.RunId}/%'"));
        Assert.Equal(0L, await ScalarAsync(factory, $"SELECT count(*) FROM outbox WHERE type = 'VerifyBattleJob'"));   // the step verifies the battle
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM battle_sessions WHERE run_id = '{run.RunId}' AND status = 'Submitted'"));
        Assert.Equal(5L, await ScalarAsync(factory, $"SELECT end_seq::bigint FROM run_floors WHERE run_id = '{run.RunId}' AND floor = 0"));
    }

    [Fact]
    public async Task Upload_TheSameBatchAgain_MakesNoSecondStep()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var batch = RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.NextFloor(3));

        await client.SendActionsAsync(run.RunId, batch, Ct);
        await client.SendActionsAsync(run.RunId, batch, Ct);

        Assert.Equal(2L, await ScalarAsync(factory, $"SELECT count(*) FROM run_steps WHERE run_id = '{run.RunId}'"));   // genesis + one
        Assert.Equal(2L, await ScalarAsync(factory, $"SELECT count(*) FROM outbox WHERE type = 'VerifyStepJob' AND key LIKE '{run.RunId}/%'"));
    }

    [Fact]
    public async Task Upload_AStepAboveTheLimit_Is400_AndStoresNothing()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?>(Quiet)
        {
            ["Verify:MaxStepActions"] = "3",
        });
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start()), Ct);

        var ex = await Assert.ThrowsAsync<GameServerApiException>(() => client.SendActionsAsync(run.RunId,
            RunLog.Batch(RunLog.Room(2), RunLog.Room(3), RunLog.Room(4), RunLog.NextFloor(5)), Ct));   // F19: four actions in one step

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal(1, (await client.GetRunAsync(run.RunId, Ct)).LastSeq);
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM run_steps WHERE run_id = '{run.RunId}'"));
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Room(2), RunLog.Room(3), RunLog.NextFloor(4)), Ct);   // three is fine
    }

    /// <summary>
    /// Review fix: the limit holds for actions without a snapshot too, so no number of plain actions can build an unbounded
    /// step for the next checkpoint or the end. A plain action is refused once only the checkpoint's place is left.
    /// </summary>
    [Fact]
    public async Task Upload_PlainActionsPastTheLimit_Are400_TheCheckpointsPlaceStaysFree()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?>(Quiet)
        {
            ["Verify:MaxStepActions"] = "3",
        });
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.Room(3)), Ct);

        var ex = await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Room(4)), Ct));   // a third plain action: no room for the checkpoint

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal(3, (await client.GetRunAsync(run.RunId, Ct)).LastSeq);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.NextFloor(4)), Ct);   // the checkpoint still fits
        Assert.Equal(4, (await client.GetRunAsync(run.RunId, Ct)).LastSeq);
    }

    /// <summary>Review fix: the end step obeys the same limit (only a log stored before the upload rule can reach it).</summary>
    [Fact]
    public async Task End_PastTheLimitFromTheLastCheckpoint_Is400_AndNoStepIsMade()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?>(Quiet)
        {
            ["Verify:MaxStepActions"] = "3",
        });
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.Room(3)), Ct);
        // A plain action stored the way an older server let it in: the end at seq 5 would be four past the checkpoint.
        await using (var insert = factory.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().CreateCommand(
            $$"""
            INSERT INTO run_actions (run_id, seq, floor, type, action, state_hash, played_at, received_at)
            VALUES ('{{run.RunId}}', 4, 0, 'enter_room', '{"type":"enter_room","floor":0}', 'h4', now(), now());
            UPDATE runs SET last_seq = 4 WHERE run_id = '{{run.RunId}}';
            """))
        {
            await insert.ExecuteNonQueryAsync(Ct);
        }

        var ex = await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.EndRunAsync(run.RunId, RunLog.End(5, RunEndStatus.Won), Ct));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM run_steps WHERE run_id = '{run.RunId}'"));   // genesis only
    }

    /// <summary>Review fix: seq 1 must be the start_run checkpoint, so every action lies inside a step.</summary>
    [Fact]
    public async Task Upload_ASeqOneThatIsNotTheStart_Is400()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        var ex = await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Room(1), RunLog.NextFloor(2)), Ct));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal(0, (await client.GetRunAsync(run.RunId, Ct)).LastSeq);
    }

    [Fact]
    public async Task Upload_AClientWithoutAPendingBattleCheckpoint_MakesOneLongerBattleStep()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        // No checkpoint between the rooms and the battle: the server cannot tell, it only cuts at snapshots (F19).
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.Room(3),
            RunLog.Battle(run.RunId, 4)), Ct);

        Assert.Equal(["0:0:1:genesis", "1:1:4:battle"], await RowsAsync(factory,
            $"SELECT step_no || ':' || from_seq || ':' || to_seq || ':' || kind FROM run_steps WHERE run_id = '{run.RunId}' ORDER BY step_no"));
        Assert.Equal(2L, await ScalarAsync(factory,
            $"SELECT count(*) FROM outbox WHERE key LIKE '{run.RunId}/0/%' AND type = 'VerifyStepJob'"));   // genesis + that one step
    }

    [Fact]
    public async Task Rollback_ConcurrentUpload_Is1108_BecauseTheEpochIsReadUnderTheRunLock()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2)), Ct);

        // The rollback holds the run row lock (as the aggregator does) while the client's upload, still on epoch 0, arrives.
        await using var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var lockRow = new NpgsqlCommand($"SELECT 1 FROM runs WHERE run_id = '{run.RunId}' FOR UPDATE", connection, transaction))
        {
            await lockRow.ExecuteNonQueryAsync(Ct);
        }

        var upload = client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Room(3)), Ct);
        await Task.Delay(1000, Ct);
        Assert.False(upload.IsCompleted, "the upload waits for the run row lock");

        await using (var rollBack = new NpgsqlCommand(
            $"UPDATE runs SET epoch = 1, verified_seq = 1, last_seq = 1, rollback_reason = 'Illegal' WHERE run_id = '{run.RunId}'",
            connection, transaction))
        {
            await rollBack.ExecuteNonQueryAsync(Ct);
        }

        await transaction.CommitAsync(Ct);

        var ex = await Assert.ThrowsAsync<GameServerApiException>(() => upload);
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RunRolledBack), (ex.StatusCode, ex.ErrorCode));   // F21
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT last_seq::bigint FROM runs WHERE run_id = '{run.RunId}'"));   // the late action stored nothing
    }

    // ---- 2.6: the stairs gate (F12) -----------------------------------------------------------------------------------

    [Fact]
    public async Task Stairs_TheFloorJustPlayedIsNotVerified_Is1107_WithRetryAfter_ThenOpens()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.NextFloor(3)), Ct);

        var blocked = await Assert.ThrowsAsync<GameServerApiException>(() => client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(3), Ct));
        await GateOpenAsync(factory, run.RunId);
        var opened = await client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(3), Ct);

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.PreviousFloorUnverified), (blocked.StatusCode, blocked.ErrorCode));
        Assert.Equal(TimeSpan.FromSeconds(2), blocked.RetryAfter);
        Assert.Equal(1, opened.Floor);
        var metrics = await PollMetricsAsync(factory, text => text.Contains("rpg_stairs_gate_total"));
        Assert.Equal("1", Sample(metrics, "rpg_stairs_gate_total", "result=\"blocked\""));
        Assert.Equal("1", Sample(metrics, "rpg_stairs_gate_total", "result=\"open\""));
    }

    /// <summary>F8: a dead-lettered step does not open the gate: the floor it ends is still unverified, so the stairs answer 1107.</summary>
    [Fact]
    public async Task Stairs_AfterTheFloorsStepIsDeadLettered_StillAnswer1107()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.NextFloor(3)), Ct);
        await ExecuteAsync(factory,
            $"UPDATE run_steps SET dead_lettered_at = now(), dead_letter_reason = 'attempts' WHERE run_id = '{run.RunId}' AND kind <> 'genesis'");

        var blocked = await Assert.ThrowsAsync<GameServerApiException>(() => client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(3), Ct));

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.PreviousFloorUnverified), (blocked.StatusCode, blocked.ErrorCode));
    }

    [Fact]
    public async Task Stairs_TheChecksRunInOrder_1105_Then1106_Then1107()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.NextFloor(2)), Ct);

        var skip = await Assert.ThrowsAsync<GameServerApiException>(() => client.GetFloorSeedAsync(run.RunId, 2, new FloorSeedRequest(2), Ct));
        var incomplete = await Assert.ThrowsAsync<GameServerApiException>(() => client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(1), Ct));
        var unverified = await Assert.ThrowsAsync<GameServerApiException>(() => client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(2), Ct));

        Assert.Equal(ApiErrors.FloorNotReachable, skip.ErrorCode);
        Assert.Equal(ApiErrors.UploadIncomplete, incomplete.ErrorCode);
        Assert.Equal(ApiErrors.PreviousFloorUnverified, unverified.ErrorCode);
    }

    [Fact]
    public async Task Stairs_ARepeatOfTheCurrentFloor_NeedsNoGate()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.NextFloor(2)), Ct);
        await GateOpenAsync(factory, run.RunId);
        var issued = await client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(2), Ct);
        await ExecuteAsync(factory, $"UPDATE run_floors SET verified_at = NULL WHERE run_id = '{run.RunId}'");

        var again = await client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(2), Ct);

        Assert.Equal(issued, again);
    }

    // ---- spec read-optimization 2.6: the stairs only read ----------------------------------------------------------------

    /// <summary>F13: a request at the stairs is answered while an upload or a verdict holds the run's row lock.</summary>
    [Fact]
    public async Task Stairs_TakeNoLock()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.NextFloor(2)), Ct);
        await using var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct);

        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await LockAsync(transaction);
            var blocked = await Assert.ThrowsAsync<GameServerApiException>(() =>
                client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(2), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.Equal(ApiErrors.PreviousFloorUnverified, blocked.ErrorCode);
        }

        await GateOpenAsync(factory, run.RunId);
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await LockAsync(transaction);
            Assert.Equal(1, (await client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(2), Ct)
                .WaitAsync(TimeSpan.FromSeconds(10), Ct)).Floor);
        }

        async Task LockAsync(NpgsqlTransaction transaction)
        {
            await using var command = new NpgsqlCommand($"SELECT 1 FROM runs WHERE run_id = '{run.RunId}' FOR UPDATE", connection, transaction);
            await command.ExecuteNonQueryAsync(Ct);
        }
    }

    /// <summary>F3: a lost answer is asked for again: the same seed, and neither answer writes to the run or its floors.</summary>
    [Fact]
    public async Task Stairs_AskedAgain_SameSeed_NothingWritten()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.NextFloor(2)), Ct);
        string Versions() => $"SELECT xmin::text FROM runs WHERE run_id = '{run.RunId}' UNION ALL (SELECT floor || ':' || xmin FROM run_floors WHERE run_id = '{run.RunId}' ORDER BY floor)";

        var waiting = await RowsAsync(factory, Versions());
        await Assert.ThrowsAsync<GameServerApiException>(() => client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(2), Ct));
        Assert.Equal(waiting, await RowsAsync(factory, Versions()));

        await GateOpenAsync(factory, run.RunId);
        var open = await RowsAsync(factory, Versions());
        var first = await client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(2), Ct);
        var second = await client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(2), Ct);

        Assert.Equal(first, second);
        Assert.Equal(open, await RowsAsync(factory, Versions()));
    }

    /// <summary>F12: the next seed is stored at next_floor, but a resume does not give it out before the floor is verified.</summary>
    [Fact]
    public async Task Resume_HoldsTheNextSeedBack_UntilTheFloorIsVerified()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.NextFloor(2)), Ct);
        Assert.Equal(2L, await ScalarAsync(factory, $"SELECT count(*) FROM run_floors WHERE run_id = '{run.RunId}'"));

        var waiting = await client.ResumeAsync(run.RunId, Ct);
        await GateOpenAsync(factory, run.RunId);
        var open = await client.ResumeAsync(run.RunId, Ct);
        var stairs = await client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(2), Ct);

        Assert.Equal([0], waiting.FloorSeeds.Select(f => f.Floor));
        Assert.Equal([0, 1], open.FloorSeeds.Select(f => f.Floor));
        Assert.Equal(stairs.FloorSeed, open.FloorSeeds[1].FloorSeed);
    }

    /// <summary>F6: only a floor's first next_floor ends it, and a repeated upload changes nothing.</summary>
    [Fact]
    public async Task ASecondNextFloor_NeverMovesTheFloorsEnd()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var batch = RunLog.Batch(RunLog.Start(), RunLog.NextFloor(2));
        await client.SendActionsAsync(run.RunId, batch, Ct);
        string Floors() => $"SELECT floor || ':' || COALESCE(end_seq, -1) || ':' || floor_seed FROM run_floors WHERE run_id = '{run.RunId}' ORDER BY floor";
        var stored = await RowsAsync(factory, Floors());

        await client.SendActionsAsync(run.RunId, batch, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.NextFloor(3)), Ct);

        Assert.Equal(2, stored.Count);
        Assert.StartsWith("0:2:", stored[0]);
        Assert.StartsWith("1:-1:", stored[1]);
        Assert.Equal(stored, await RowsAsync(factory, Floors()));
    }

    // ---- 2.4: the epoch (F11) -----------------------------------------------------------------------------------------

    [Fact]
    public async Task AStaleEpoch_Is1108_OnUploadStairsAndEnd_AndStoresNothing()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2)), Ct);
        await ExecuteAsync(factory,
            $"UPDATE runs SET epoch = 2, verified_seq = 1, rollback_reason = 'Illegal' WHERE run_id = '{run.RunId}'");

        var upload = await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Room(3)), Ct));
        var stairs = await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.GetFloorSeedAsync(run.RunId, 1, new FloorSeedRequest(2), Ct));
        var end = await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.EndRunAsync(run.RunId, RunLog.End(3, RunEndStatus.Lost), Ct));

        foreach (var ex in new[] { upload, stairs, end })
        {
            Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RunRolledBack), (ex.StatusCode, ex.ErrorCode));
            Assert.Equal((2, 1, "Illegal"), (ex.Problem?.Epoch, ex.Problem?.RollbackSeq, ex.Problem?.Reason));
        }

        Assert.Equal(2, (await client.GetRunAsync(run.RunId, Ct)).LastSeq);
        // The client that rebuilt from /resume sends the new epoch and carries on.
        var ack = await client.SendActionsAsync(run.RunId, new RunActionBatch([RunLog.Room(3)], Epoch: 2), Ct);
        Assert.Equal((3, 2, 1), (ack.LastSeq, ack.Epoch, ack.VerifiedSeq));
    }

    // ---- 2.2 and the end (F13) --------------------------------------------------------------------------------------

    [Fact]
    public async Task AWin_CreatesTheEndStep_AndStaysVerifying()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.NextFloor(3)), Ct);

        var end = await client.EndRunAsync(run.RunId, RunLog.End(4, RunEndStatus.Won), Ct);

        Assert.Equal(RunStatus.Verifying, end.Status);
        Assert.Equal(["genesis", "segment", "end"], await RowsAsync(factory,
            $"SELECT kind FROM run_steps WHERE run_id = '{run.RunId}' ORDER BY step_no"));
        Assert.Equal(4L, await ScalarAsync(factory, $"SELECT end_seq::bigint FROM runs WHERE run_id = '{run.RunId}'"));
        Assert.Equal(3L, await ScalarAsync(factory, $"SELECT count(*) FROM outbox WHERE type = 'VerifyStepJob' AND key LIKE '{run.RunId}/%'"));
    }

    [Fact]
    public async Task AWinThatIsTheFirstUpload_IsRefused_ItHasNoCheckpointToBeVerifiedFrom()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        var ex = await Assert.ThrowsAsync<GameServerApiException>(() => client.EndRunAsync(run.RunId, RunLog.End(1, RunEndStatus.Won), Ct));

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.UploadIncomplete), (ex.StatusCode, ex.ErrorCode));
        Assert.Equal(RunStatus.Active, (await client.GetRunAsync(run.RunId, Ct)).Status);   // never Verifying, never Won
        Assert.Equal(0, (await client.GetRunAsync(run.RunId, Ct)).LastSeq);
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM run_steps WHERE run_id = '{run.RunId}'"));   // the genesis step only
    }

    [Fact]
    public async Task ADeath_GetsAnOrdinarySegmentStep_NotAnEndStepThatDemandsAWin()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var byEndpoint = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(byEndpoint.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2)), Ct);
        await client.EndRunAsync(byEndpoint.RunId, RunLog.End(3, RunEndStatus.Lost), Ct);
        var queued = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(queued.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2),
            new RunActionRequest(3, new RunAction(RunActionTypes.End, 0), "h3", RunLog.PlayedAt, RunLog.Snapshot(3))), Ct);

        Assert.Equal(["genesis", "segment"], await RowsAsync(factory, $"SELECT kind FROM run_steps WHERE run_id = '{byEndpoint.RunId}' ORDER BY step_no"));
        Assert.Equal(["genesis", "segment"], await RowsAsync(factory, $"SELECT kind FROM run_steps WHERE run_id = '{queued.RunId}' ORDER BY step_no"));
    }

    /// <summary>Spec drop-kafka (user, 2026-11-29): a start the API rejects at upload (the anchor is already there and differs)
    /// is a run_rollbacks row with its mismatch seq, and it is counted as an anti-cheat event like the worker's.</summary>
    [Fact]
    public async Task AForgedStart_RejectedAtUpload_IsARollbackRow_AndAnAntiCheatEvent()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory, $"UPDATE runs SET genesis_hash = 'the-servers-start' WHERE run_id = '{run.RunId}'");

        var refused = await Assert.ThrowsAsync<GameServerApiException>(() => client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start()), Ct));

        Assert.Equal(ApiErrors.RunNotActive, refused.ErrorCode);   // the start itself ended the run
        Assert.Equal(["1|0|-1|GenesisMismatch|true|1"], await RowsAsync(factory,
            "SELECT epoch || '|' || rollback_to_seq || '|' || rejected_step_no || '|' || reason || '|' || terminal || '|' || mismatch_seq" +
            $" FROM run_rollbacks WHERE run_id = '{run.RunId}'"));
        var metrics = await RunTests.PollMetricsAsync(factory, text => text.Contains("rpg_anticheat_events_total"));
        Assert.Matches(@"rpg_anticheat_events_total\{[^}]*kind=""StateMismatch""[^}]*\} 1(\s|$)", metrics);
    }

    // ---- 2.6, 2.7: resume and the floor read model (F25, scenario 4) -----------------------------------------------

    [Fact]
    public async Task Resume_BeforeAnyUpload_ServesTheServersOwnStartSnapshot()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var early = await client.ResumeAsync(run.RunId, Ct);
        await ExecuteAsync(factory,
            $"UPDATE runs SET genesis_hash = 'g', genesis_snapshot = '{{\"schemaVersion\":1,\"server\":true}}' WHERE run_id = '{run.RunId}'");

        var resumed = await client.ResumeAsync(run.RunId, Ct);

        Assert.Equal(JsonValueKind.Null, early.Snapshot.ValueKind);   // the anchor job has not finished yet
        Assert.Equal(0, resumed.CheckpointSeq);
        Assert.True(resumed.Snapshot.GetProperty("server").GetBoolean());
        Assert.Empty(resumed.Tail);
        Assert.Single(resumed.FloorSeeds);
    }

    [Fact]
    public async Task Resume_AtSeqOne_ServesTheServersSnapshot_NotTheClients()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2)), Ct);
        await ExecuteAsync(factory,
            $"UPDATE runs SET genesis_hash = 'g', verified_seq = 1, genesis_snapshot = '{{\"schemaVersion\":1,\"server\":true}}' WHERE run_id = '{run.RunId}'");

        var resumed = await client.ResumeAsync(run.RunId, Ct);

        Assert.Equal(1, resumed.CheckpointSeq);
        Assert.True(resumed.Snapshot.GetProperty("server").GetBoolean());   // not the client's {"marker":1,…}
        Assert.Equal([2], resumed.Tail.Select(a => a.Seq));
        Assert.Equal(1, resumed.VerifiedSeq);
    }

    /// <summary>Review fix: before the genesis job has written the server's start, resume serves no snapshot (the client
    /// retries), never the client's own seq 1 claim.</summary>
    [Fact]
    public async Task Resume_AtSeqOne_BeforeGenesis_ServesNoSnapshot_NotTheClients()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2)), Ct);

        var resumed = await client.ResumeAsync(run.RunId, Ct);

        Assert.Equal(JsonValueKind.Null, resumed.Snapshot.ValueKind);   // not the client's {"marker":1,…}
    }

    /// <summary>Spec hash-id-lists H12: a verified checkpoint is served as the verifier's own state when the step ending there
    /// wrote it (a claim that hashes to something else must never be what a rolled-back run is rebuilt from), else as claimed.</summary>
    [Fact]
    public async Task Resume_ServesTheVerifiersSnapshotOfACheckpoint_OverTheClaim()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.NextFloor(3)), Ct);
        await ExecuteAsync(factory, $"UPDATE runs SET genesis_hash = 'g', verified_seq = 3 WHERE run_id = '{run.RunId}'");

        var claimed = await client.ResumeAsync(run.RunId, Ct);
        await ExecuteAsync(factory,
            $"UPDATE run_actions SET verified_snapshot = '{{\"schemaVersion\":1,\"verifier\":true}}' WHERE run_id = '{run.RunId}' AND seq = 3");
        var verified = await client.ResumeAsync(run.RunId, Ct);

        Assert.Equal((3, 3), (claimed.CheckpointSeq, verified.CheckpointSeq));
        Assert.False(claimed.Snapshot.TryGetProperty("verifier", out _));   // no verified state yet: the claim, as before
        Assert.True(verified.Snapshot.GetProperty("verifier").GetBoolean());
        Assert.Empty(verified.Tail);
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM run_actions WHERE run_id = '{run.RunId}' AND seq = 3 AND snapshot IS NOT NULL AND NOT snapshot ? 'verifier'"));
    }

    [Fact]
    public async Task FloorDigest_Is404UntilVerified_ThenServedToItsOwnerOnly()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var alice = await ClientAsync(factory, "alice");
        var bob = await ClientAsync(factory, "bob");
        var run = await alice.StartFencedRunAsync(Start, Ct);
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", Token(factory, "alice"));
        using var missing = await http.GetAsync($"/api/v1/runs/{run.RunId}/floors/0", Ct);
        await ExecuteAsync(factory,
            $"UPDATE run_floors SET digest = '{{\"floor\":0,\"floorHash\":\"abc\"}}', verified_at = now() WHERE run_id = '{run.RunId}' AND floor = 0");

        using var served = await http.GetAsync($"/api/v1/runs/{run.RunId}/floors/0", Ct);
        var other = factory.CreateClient();
        other.DefaultRequestHeaders.Authorization = new("Bearer", Token(factory, "bob"));
        using var hidden = await other.GetAsync($"/api/v1/runs/{run.RunId}/floors/0", Ct);

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("abc", (await served.Content.ReadFromJsonAsync<FloorDigestResponse>(RpgJson.Options, Ct))!.Digest.GetProperty("floorHash").GetString());
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);   // another player's run answers like a missing one
        _ = bob;
    }

    [Fact]
    public async Task Steps_AreListedInDevelopment_ForTheOwnerOnly()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var alice = await ClientAsync(factory, "alice");
        var run = await alice.StartFencedRunAsync(Start, Ct);
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", Token(factory, "alice"));
        var other = factory.CreateClient();
        other.DefaultRequestHeaders.Authorization = new("Bearer", Token(factory, "bob"));

        var steps = await http.GetFromJsonAsync<List<RunStepDto>>($"/api/v1/runs/{run.RunId}/steps", RpgJson.Options, Ct);
        using var hidden = await other.GetAsync($"/api/v1/runs/{run.RunId}/steps", Ct);

        Assert.Equal([(0, StepKind.Genesis, StepStatus.Pending)], steps!.Select(s => (s.StepNo, s.Kind, s.Status)));
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

}
