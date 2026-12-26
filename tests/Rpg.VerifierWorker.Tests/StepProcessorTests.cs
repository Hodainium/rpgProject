using System.Text.Json;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.Verification;
using Rpg.VerifierWorker.Tests.Infrastructure;
using static Rpg.VerifierWorker.Tests.Infrastructure.WorkerHarness;

namespace Rpg.VerifierWorker.Tests;

/// <summary>
/// Spec run-verify 2.0 to 2.5 and 4 (F1, F2, F4 to F10, F13 to F16, F20, F23, F24): one step job from start to decision, with the
/// fake step runner standing in for Godot, a real Postgres and a real Redis. The aggregator runs inside the commit, so
/// the same tests cover the verified prefix, the links, the gems and the rollback.
/// </summary>
[Collection(StackCollection.Name)]
public class StepProcessorTests(Stack stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<WorkerHarness> CreateAsync(Stack stack, Dictionary<string, string?>? settings = null,
        string? postgres = null, string? redis = null) =>
        WorkerHarness.CreateAsync(stack, settings, postgres, redis);

    private static BattleFacts BossFacts => new("enc.boss", ["boss.lich"], ["warrior"]);

    /// <summary>A run whose start is verified: seq 1 uploaded with the anchor's hash and the genesis job done.</summary>
    private static async Task<SeededRun> VerifiedStartAsync(WorkerHarness worker, Guid? player = null, string status = "Active")
    {
        var run = await worker.SeedRunAsync(status, 0, player);
        await worker.UploadAsync(run, 1, RunActionTypes.StartRun, snapshot: true, hash: FakeStepRunner.GenesisHash);
        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct);
        Assert.Equal("verified", decision.Result);
        Assert.Equal(1, (await worker.RunStateAsync(run)).VerifiedSeq);
        return run;
    }

    private static Task<string?> Status(WorkerHarness worker, SeededRun run, int stepNo) =>
        worker.ScalarAsync<string>("SELECT status FROM run_steps WHERE run_id = $1 AND step_no = $2", run.RunId, stepNo);

    private static async Task<long> WalletAsync(WorkerHarness worker, SeededRun run) =>
        await worker.Economy.ScalarAsync<int?>("SELECT gems::int FROM wallets WHERE player_id = $1", run.PlayerId) ?? 0;

    // ---- the genesis anchor (2.0, F23, F24) -------------------------------------------------------------------------

    [Fact]
    public async Task Genesis_StoresTheServersOwnStart_AndWaitsForTheClaim()
    {
        await using var worker = await CreateAsync(stack);
        var run = await worker.SeedRunAsync();

        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct);

        Assert.Equal((JobAction.Ack, "verified"), (decision.Action, decision.Result));
        Assert.Equal(FakeStepRunner.GenesisHash, await worker.ScalarAsync<string>("SELECT genesis_hash FROM runs WHERE run_id = $1", run.RunId));
        Assert.Equal(1L, await worker.ScalarAsync<long>(
            "SELECT count(*) FROM runs WHERE run_id = $1 AND genesis_snapshot @> '{\"genesis\": true}'", run.RunId));
        Assert.Equal(0, (await worker.RunStateAsync(run)).VerifiedSeq);   // no seq 1 yet: nothing to compare
        Assert.Equal("Verified", await Status(worker, run, 0));
        Assert.Null(worker.StepRunner.Requests[0].StartSnapshot);   // the job rebuilds the start from the server's inputs only
        Assert.Equal("11", worker.StepRunner.Requests[0].FloorSeeds[0]);
    }

    [Fact]
    public async Task Step_CarriesTheRunsCardPoolFromPostgres_AndNoneForARunStartedWithoutCards()
    {
        // Spec card-collection 2.5: the pool is a server input read from `runs`, never from the client.
        await using var worker = await CreateAsync(stack);
        var plain = await worker.SeedRunAsync();
        var pooled = await worker.SeedRunAsync();
        await worker.ExecuteAsync("UPDATE runs SET card_pool = $2::jsonb WHERE run_id = $1", pooled.RunId, "[\"item.core1\",\"item.e1\"]");

        await worker.Steps.ProcessAsync(StepJobOf(plain, 0), Ct);
        await worker.Steps.ProcessAsync(StepJobOf(pooled, 0), Ct);

        Assert.Null(worker.StepRunner.Requests[0].CardPool);
        Assert.Equal(["item.core1", "item.e1"], worker.StepRunner.Requests[1].CardPool);
    }

    [Fact]
    public async Task Genesis_AClaimThatMatchesTheAnchor_SetsVerifiedSeqToOne_UploadFirstOrAnchorFirst()
    {
        await using var worker = await CreateAsync(stack);

        // Upload first: the genesis commit compares when the anchor arrives.
        var first = await VerifiedStartAsync(worker);
        Assert.Equal(("Active", 0, 1), ((await worker.RunStateAsync(first)).Status, (await worker.RunStateAsync(first)).Epoch,
            (await worker.RunStateAsync(first)).VerifiedSeq));

        // Anchor first: the upload's own aggregation compares (the API runs RunAggregator in the upload transaction).
        var second = await worker.SeedRunAsync();
        await worker.Steps.ProcessAsync(StepJobOf(second, 0), Ct);
        await worker.UploadAsync(second, 1, RunActionTypes.StartRun, snapshot: true, hash: FakeStepRunner.GenesisHash);
        await AggregateAsync(worker, second);
        Assert.Equal(1, (await worker.RunStateAsync(second)).VerifiedSeq);
    }

    [Fact]
    public async Task Genesis_AForgedStart_EndsTheRun_Rejected_WhenTheAnchorArrivesAfterTheClaim()
    {
        await using var worker = await CreateAsync(stack);
        var run = await worker.SeedRunAsync();
        await worker.UploadAsync(run, 1, RunActionTypes.StartRun, snapshot: true, hash: "a-richer-start");
        await worker.UploadAsync(run, 2);
        await worker.UploadAsync(run, 3, RunActionTypes.NextFloor, snapshot: true);

        await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct);

        var state = await worker.RunStateAsync(run);
        Assert.Equal("Rejected", state.Status);
        Assert.Equal(0, state.VerifiedSeq);
        Assert.Equal(0, state.LastSeq);   // everything after the anchor is archived
        Assert.Equal(3L, await worker.ScalarAsync<long>("SELECT count(*) FROM run_actions_voided WHERE run_id = $1", run.RunId));
        Assert.Equal("Voided", await Status(worker, run, 1));
        Assert.Equal("Verified", await Status(worker, run, 0));   // the anchor itself stays
        // Spec drop-kafka 3.3: the rollback's record (epoch it started, back to, the step, why, what it voided, terminal).
        Assert.Equal(["1|0|-1|GenesisMismatch|3|0|true"], await worker.StringsAsync(
            "SELECT epoch || '|' || rollback_to_seq || '|' || rejected_step_no || '|' || reason || '|' || voided_actions || '|' || voided_battles || '|' || terminal FROM run_rollbacks WHERE run_id = $1",
            run.RunId));
        Assert.Equal(1, worker.Metrics.Count("rpg.run_rollbacks", "terminal=True"));
    }

    [Fact]
    public async Task Genesis_AForgedStart_IsRejectedAtTheUpload_WhenTheAnchorIsAlreadyThere()
    {
        await using var worker = await CreateAsync(stack);
        var run = await worker.SeedRunAsync();
        await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct);
        await worker.UploadAsync(run, 1, RunActionTypes.StartRun, snapshot: true, hash: "forged");

        var result = await AggregateAsync(worker, run);

        Assert.Equal("rejected", result.Result);
        Assert.Equal(Rpg.Contracts.Runs.StepMismatchReason.GenesisMismatch, result.Reason);
        Assert.Equal("Rejected", (await worker.RunStateAsync(run)).Status);
    }

    [Fact]
    public async Task Genesis_ARunAbandonedBeforeTheJobRan_IsANoOp_NoGodotRun()
    {
        await using var worker = await CreateAsync(stack);
        var run = await worker.SeedRunAsync(runStatus: "Abandoned");

        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct);

        Assert.Equal(new JobDecision(JobAction.Ack, "run_gone"), decision);
        Assert.Equal(0, worker.StepRunner.Calls);
        Assert.Equal("Voided", await Status(worker, run, 0));
        Assert.Equal(1, worker.Metrics.Count("rpg.step_jobs", "result=run_gone"));
    }

    [Fact]
    public async Task Genesis_ADeadLetteredJob_LeavesTheUploadsStoredAndTheGateShut()
    {
        await using var worker = await CreateAsync(stack, new Dictionary<string, string?> { ["Verifier:MaxAttempts"] = "1" });
        var run = await worker.SeedRunAsync();
        await worker.UploadAsync(run, 1, RunActionTypes.StartRun, snapshot: true, hash: FakeStepRunner.GenesisHash);
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Error());

        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct);

        Assert.Equal(JobAction.DeadLetter, decision.Action);
        Assert.Equal("attempts", decision.Reason);
        var state = await worker.RunStateAsync(run);
        Assert.Equal(("Active", 0, 0, 1), (state.Status, state.Epoch, state.VerifiedSeq, state.LastSeq));
        Assert.Equal("Pending", await Status(worker, run, 0));
        Assert.NotNull(await worker.ScalarAsync<DateTime?>("SELECT dead_lettered_at FROM run_steps WHERE run_id = $1 AND step_no = 0", run.RunId));
        Assert.Equal(0, await worker.ScalarAsync<int>("SELECT verified_seq FROM runs WHERE run_id = $1", run.RunId));
    }

    /// <summary>
    /// Review fix: step 1 waiting for the genesis job's snapshot spends none of its attempts, so a slow genesis cannot make
    /// step 1's first real runner error a dead letter.
    /// </summary>
    [Fact]
    public async Task StepOne_WaitingForGenesis_SpendsNoAttempts_AndItsFirstRealErrorIsRetried()
    {
        await using var worker = await CreateAsync(stack);
        var run = await worker.SeedRunAsync();
        await worker.UploadAsync(run, 1, RunActionTypes.StartRun, snapshot: true, hash: FakeStepRunner.GenesisHash);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);   // step 1: 1 to 2

        for (var i = 0; i < 25; i++)   // more waits than MaxAttempts * 4, the old limit
        {
            var waiting = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);
            Assert.Equal((JobAction.Retry, "postponed"), (waiting.Action, waiting.Result));
        }

        Assert.Equal(0, await worker.ScalarAsync<int>("SELECT attempts FROM run_steps WHERE run_id = $1 AND step_no = 1", run.RunId));
        Assert.Equal(0, worker.StepRunner.Calls);   // no Godot run while waiting

        await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct);   // genesis lands
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Error());
        var first = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal(JobAction.Retry, first.Action);   // one attempt of five, not a dead letter
        Assert.Equal(1, await worker.ScalarAsync<int>("SELECT attempts FROM run_steps WHERE run_id = $1 AND step_no = 1", run.RunId));
    }

    /// <summary>Review fix: once the genesis step is dead-lettered nothing will write the snapshot, and step 1 follows it.</summary>
    [Fact]
    public async Task StepOne_IsDeadLettered_OnlyOnceGenesisIs()
    {
        await using var worker = await CreateAsync(stack, new Dictionary<string, string?> { ["Verifier:MaxAttempts"] = "1" });
        var run = await worker.SeedRunAsync();
        await worker.UploadAsync(run, 1, RunActionTypes.StartRun, snapshot: true, hash: FakeStepRunner.GenesisHash);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);
        Assert.Equal(JobAction.Retry, (await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct)).Action);

        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Error());
        Assert.Equal(JobAction.DeadLetter, (await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct)).Action);
        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal((JobAction.DeadLetter, "genesis_missing"), (decision.Action, decision.Reason));
        Assert.Equal("Pending", await Status(worker, run, 1));
        Assert.Equal("genesis_missing", await worker.ScalarAsync<string>(
            "SELECT dead_letter_reason FROM run_steps WHERE run_id = $1 AND step_no = 1", run.RunId));
    }

    // ---- the verified prefix, links and floors (2.3) -----------------------------------------------------------------

    [Fact]
    public async Task Steps_VerifyInAnyOrder_ButTheFloorIsVerifiedOnlyOnceThePrefixReachesItsEnd()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2);
        await worker.UploadAsync(run, 3, RunActionTypes.Battle, snapshot: true);          // step 1: 1 to 3
        await worker.UploadAsync(run, 4);
        await worker.UploadAsync(run, 5, RunActionTypes.NextFloor, snapshot: true);        // step 2: 3 to 5, leaves floor 0

        var later = await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);              // F6: out of order
        Assert.Equal("verified", later.Result);
        Assert.Equal(1, (await worker.RunStateAsync(run)).VerifiedSeq);
        Assert.Null(await worker.ScalarAsync<DateTime?>("SELECT verified_at FROM run_floors WHERE run_id = $1 AND floor = 0", run.RunId));

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal(5, (await worker.RunStateAsync(run)).VerifiedSeq);
        Assert.NotNull(await worker.ScalarAsync<DateTime?>("SELECT verified_at FROM run_floors WHERE run_id = $1 AND floor = 0", run.RunId));
        Assert.Equal(["0|5"], await worker.StringsAsync(
            "SELECT floor || '|' || end_seq FROM run_floors WHERE run_id = $1 AND verified_at IS NOT NULL", run.RunId));
        Assert.True(worker.Metrics.Count("rpg.fanin", "result=waiting") >= 1);   // the later step waited for the earlier one
    }

    /// <summary>The honest verdict, carrying the state the replay reached as the real step runner does (spec hash-id-lists H12).</summary>
    private static StepRun Reaching(WorkerHarness worker, StepRequest request) =>
        FakeStepRunner.Ok(worker.StepRunner.Honest(request).Verdict! with
        {
            EndSnapshot = JsonDocument.Parse($$"""{"schemaVersion":1,"verifierAt":{{request.ToSeq}}}""").RootElement.Clone(),
        });

    /// <summary>
    /// Spec hash-id-lists H12: a verified step's end state is kept beside the client's claim, the next step starts from it, and it
    /// stays out of the stored verdict. A checkpoint forged after its step verified is rejected at the next step's start, and the
    /// rollback to it leaves the verifier's state as the one a resume serves, so the rebuilt run is never the forged one.
    /// </summary>
    [Fact]
    public async Task AVerifiedStepKeepsTheStateItReached_TheNextStepStartsFromIt_AndAForgedClaimNeverComesBack()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);              // step 1: 1 to 2
        await worker.UploadAsync(run, 3, RunActionTypes.NextFloor, snapshot: true, floor: 1);    // step 2: 2 to 3
        worker.StepRunner.Handler = (request, _) => Task.FromResult(request.ToSeq == 3
            ? FakeStepRunner.Rejected(StepMismatchReason.SnapshotHashMismatch, request.FromSeq)   // the claim at 2 is forged
            : Reaching(worker, request));

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal(1L, await worker.ScalarAsync<long>(
            "SELECT count(*) FROM run_actions WHERE run_id = $1 AND seq = 2 AND verified_snapshot @> '{\"verifierAt\": 2}' AND snapshot @> '{\"marker\": 1}'",
            run.RunId));   // the claim stays as claimed, for the audit
        Assert.Equal(0L, await worker.ScalarAsync<long>(
            "SELECT count(*) FROM run_steps WHERE run_id = $1 AND verdict ? 'endSnapshot' AND kind <> 'genesis'", run.RunId));

        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);

        Assert.Equal(2, worker.StepRunner.Requests[^1].StartSnapshot!.Value.GetProperty("verifierAt").GetInt32());   // not the claim
        var state = await worker.RunStateAsync(run);
        Assert.Equal(("Active", 1, 2, 2), (state.Status, state.Epoch, state.VerifiedSeq, state.LastSeq));   // rolled back to 2
        Assert.Equal(1L, await worker.ScalarAsync<long>(
            "SELECT count(*) FROM run_actions WHERE run_id = $1 AND seq = 2 AND COALESCE(verified_snapshot, snapshot) @> '{\"verifierAt\": 2}'",
            run.RunId));   // what GET /resume serves (RunVerifyTests.Resume_ServesTheVerifiersSnapshotOfACheckpoint_OverTheClaim)
    }

    [Fact]
    public async Task ABrokenLink_RollsTheRunBack_BlamingTheLaterStep()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);   // step 1: 1 to 2
        await worker.UploadAsync(run, 3, RunActionTypes.NextFloor, snapshot: true, floor: 1);   // step 2: 2 to 3
        worker.StepRunner.Handler = (request, _) => Task.FromResult(request.ToSeq == 2
            ? FakeStepRunner.Ok(new StepVerdict(ReplayVerdict.Verified, null, null, null, "h1", "not-what-the-next-step-starts-from",
                null, [], null, "", "fake", DateTimeOffset.UtcNow))
            : worker.StepRunner.Honest(request));

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);
        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);

        var state = await worker.RunStateAsync(run);
        Assert.Equal(("Active", 1, 1, 1), (state.Status, state.Epoch, state.VerifiedSeq, state.LastSeq));
        Assert.Equal(["LinkBroken|false"], await worker.StringsAsync("SELECT reason || '|' || terminal FROM run_rollbacks WHERE run_id = $1", run.RunId));
    }

    /// <summary>
    /// A rollback voids the battles past its checkpoint: the voided battle no longer reads as Verified, and the next epoch's
    /// battle at that seq is not hidden by it. Spec read-optimization 2.6, F5: the rollback goes back to before next_floor, so
    /// the next floor, whose seed was stored but never given out, goes too.
    /// </summary>
    [Fact]
    public async Task ARollbackBeforeTheStairs_DropsTheNextFloor_AndEveryVoidedBattle()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);          // step 1: 1 to 2
        await worker.UploadAsync(run, 3, RunActionTypes.Battle, snapshot: true, floor: 1);   // step 2: 2 to 3, the battle
        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);
        Assert.Equal(["Verified"], await worker.StringsAsync("SELECT status FROM battle_sessions WHERE run_id = $1", run.RunId));
        Assert.Equal(["0", "1"], await worker.StringsAsync("SELECT floor::text FROM run_floors WHERE run_id = $1 ORDER BY floor", run.RunId));

        worker.StepRunner.Handler = (request, _) => Task.FromResult(request.ToSeq == 2
            ? FakeStepRunner.Ok(new StepVerdict(ReplayVerdict.Verified, null, null, null, "h1", "not-what-the-next-step-starts-from",
                null, [], null, "", "fake", DateTimeOffset.UtcNow))
            : worker.StepRunner.Honest(request));
        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // the broken link rolls the run back to seq 1

        Assert.Equal(1, (await worker.RunStateAsync(run)).VerifiedSeq);
        Assert.Equal(0L, await worker.ScalarAsync<long>("SELECT count(*) FROM battle_sessions WHERE run_id = $1", run.RunId));
        Assert.Equal(["0:-1:false"], await worker.StringsAsync(
            "SELECT floor || ':' || COALESCE(end_seq, -1) || ':' || (verified_at IS NOT NULL) FROM run_floors WHERE run_id = $1", run.RunId));
        Assert.Equal(0, await CurrentFloorAsync(worker, run));
    }

    private static Task<int> CurrentFloorAsync(WorkerHarness worker, SeededRun run) =>
        worker.ScalarAsync<int>("SELECT current_floor FROM runs WHERE run_id = $1", run.RunId);

    /// <summary>
    /// Spec read-optimization 2.6: the verdict that verifies a floor makes the next one current, in its own transaction. The rest
    /// stop after it is labelled with the floor being left; a step that ends inside it (the client's 100-action checkpoint) has
    /// the next floor's seed in its input, and when it is rejected (F5) the floor and its seed stay.
    /// </summary>
    [Fact]
    public async Task ARollbackAtTheRestStop_KeepsTheFloorAndItsSeed()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);   // step 1: leaves floor 0
        await worker.UploadAsync(run, 3, "choose");
        await worker.UploadAsync(run, 4, "choose", snapshot: true);                    // step 2: ends in the rest stop
        Assert.Equal(0, await CurrentFloorAsync(worker, run));

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal(1, await CurrentFloorAsync(worker, run));
        worker.StepRunner.Handler = (request, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.StateHashMismatch, 3));
        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);

        Assert.Equal("12", worker.StepRunner.Requests[^1].FloorSeeds[1]);
        var state = await worker.RunStateAsync(run);
        Assert.Equal(("Active", 1, 2, 2), (state.Status, state.Epoch, state.VerifiedSeq, state.LastSeq));
        Assert.Equal(1, await CurrentFloorAsync(worker, run));
        Assert.Equal(["0:2:11:true", "1:-1:12:false"], await worker.StringsAsync(
            "SELECT floor || ':' || COALESCE(end_seq, -1) || ':' || floor_seed || ':' || (verified_at IS NOT NULL) FROM run_floors WHERE run_id = $1 ORDER BY floor",
            run.RunId));
    }

    /// <summary>Spec read-optimization F7: a floor verified after the run was abandoned does not move it, so its end and its
    /// verified fact name the same floor.</summary>
    [Fact]
    public async Task AFloorVerifiedAfterAnAbandon_DoesNotMoveTheRun()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);
        await worker.ExecuteAsync("UPDATE runs SET status = 'Abandoned', ended_at = now() WHERE run_id = $1", run.RunId);

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.NotNull(await worker.ScalarAsync<DateTime?>("SELECT verified_at FROM run_floors WHERE run_id = $1 AND floor = 0", run.RunId));
        Assert.Equal(0, await CurrentFloorAsync(worker, run));
    }

    [Fact]
    public async Task AFabricatedBattle_IsRejectedAsConditionsMismatch_RollsTheRunBack_AndNothingIsPaid()
    {
        await using var worker = await CreateAsync(stack);
        worker.StepRunner.Facts = BossFacts;   // were it replayed, this battle would pay for beating a boss
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2);
        await worker.UploadAsync(run, 3, RunActionTypes.Battle, snapshot: true);   // step 1: 1 to 3, the "boss"
        // Godot finds the claimed conditions are not what the run produces at this point: the step is rejected before the
        // battle is replayed, so the result carries no battle verdict at all (F15).
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.ConditionsMismatch, seq: 3));

        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal("rejected", decision.Result);
        var state = await worker.RunStateAsync(run);
        Assert.Equal(("Active", 1, 1, 1), (state.Status, state.Epoch, state.VerifiedSeq, state.LastSeq));   // back to the verified checkpoint
        Assert.Equal(0L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger WHERE player_id = $1", run.PlayerId));
        Assert.Equal(0L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM completion_marks WHERE player_id = $1", run.PlayerId));
        Assert.Equal(0, await WalletAsync(worker, run));
        Assert.Equal(0L, await worker.ScalarAsync<long>("SELECT count(*) FROM battle_sessions WHERE run_id = $1", run.RunId));
        Assert.Equal(1L, await worker.ScalarAsync<long>(
            "SELECT count(*) FROM battle_sessions_voided WHERE run_id = $1 AND status = 'Submitted'", run.RunId));   // archived, never decided
        // Spec drop-kafka 3.3: one row with what RunRolledBack carried; its counts are the archives'.
        var voidedActions = await worker.ScalarAsync<long>("SELECT count(*) FROM run_actions_voided WHERE run_id = $1 AND epoch = 0", run.RunId);
        // ... and the action the mismatch was found at (what AntiCheatAlert carried).
        Assert.Equal([$"1|1|1|ConditionsMismatch|{voidedActions}|1|false|3"], await worker.StringsAsync(
            "SELECT epoch || '|' || rollback_to_seq || '|' || rejected_step_no || '|' || reason || '|' || voided_actions || '|' || voided_battles || '|' || terminal || '|' || mismatch_seq FROM run_rollbacks WHERE run_id = $1",
            run.RunId));
        Assert.Equal(1, worker.Metrics.Count("rpg.step_mismatches", "reason=ConditionsMismatch"));
        Assert.Equal(1, worker.Metrics.Count("rpg.anticheat_events"));

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // the same decision delivered again: no second record
        Assert.Equal(1L, await worker.ScalarAsync<long>("SELECT count(*) FROM run_rollbacks WHERE run_id = $1", run.RunId));
    }

    [Fact]
    public async Task TheAggregatorsDecision_IsWrittenInTheStepVerdictsTransaction_AllOrNothing()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);   // step 1: 1 to 2
        worker.StepRunner.Handler = (request, _) => Task.FromResult(FakeStepRunner.Ok(new StepVerdict(ReplayVerdict.Rejected, 2002,
            "ReplayMismatch", new StepMismatch(StepMismatchReason.StateHashMismatch, 2, "d"), request.StartStateHash!, "", null, [], null,
            "", "fake", DateTimeOffset.UtcNow)));
        // The last row the decision writes fails: nothing the transaction did may remain (F18, scenario 3's other half).
        await worker.ExecuteAsync(
            """
            CREATE FUNCTION fail_rollback() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN RAISE EXCEPTION 'injected'; END $$;
            CREATE TRIGGER fail_rollback BEFORE INSERT ON run_rollbacks FOR EACH ROW EXECUTE FUNCTION fail_rollback();
            """);

        await Assert.ThrowsAnyAsync<Exception>(() => worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct));

        var state = await worker.RunStateAsync(run);
        Assert.Equal((0, 1), (state.Epoch, state.VerifiedSeq));   // no rollback
        Assert.Equal("Pending", await worker.ScalarAsync<string>("SELECT status FROM run_steps WHERE run_id = $1 AND step_no = 1", run.RunId));
        Assert.Equal(0L, await worker.ScalarAsync<long>("SELECT count(*) FROM run_rollbacks WHERE run_id = $1", run.RunId));
        Assert.Equal(0L, await worker.ScalarAsync<long>("SELECT count(*) FROM run_actions_voided WHERE run_id = $1", run.RunId));

        // Without the fault, the verdict, the rollback and its record land together.
        await worker.ExecuteAsync("DROP TRIGGER fail_rollback ON run_rollbacks");
        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal(1, (await worker.RunStateAsync(run)).Epoch);
        Assert.Equal(["StateHashMismatch|false"], await worker.StringsAsync("SELECT reason || '|' || terminal FROM run_rollbacks WHERE run_id = $1", run.RunId));
    }

    [Fact]
    public async Task AFloorsDigest_IsStored_WhenItsStepEntersTheVerifiedPrefix()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);
        worker.StepRunner.Handler = (request, _) => Task.FromResult(FakeStepRunner.Ok(new StepVerdict(ReplayVerdict.Verified, null, null,
            null, request.StartStateHash!, request.Actions[^1].StateHash, null, [],
            JsonDocument.Parse("""{"floor":0,"floorHash":"abc","rooms":[{"cell":1,"role":"Boss"}]}""").RootElement.Clone(), "", "fake",
            DateTimeOffset.UtcNow)));

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal("abc", await worker.ScalarAsync<string>("SELECT digest->>'floorHash' FROM run_floors WHERE run_id = $1 AND floor = 0", run.RunId));
    }

    // ---- battles, payouts from the verified prefix (2.5, F14; spec economy-split E3) ----------------------------------

    [Fact]
    public async Task ABattleStep_CommitsTheBattleVerdict_AndIsPaidOnlyWhenThePrefixReachesIt()
    {
        await using var worker = await CreateAsync(stack);
        worker.StepRunner.Facts = BossFacts;
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);          // step 1: 1 to 2
        await worker.UploadAsync(run, 3, RunActionTypes.Battle, snapshot: true, floor: 1);   // step 2: 2 to 3, the battle

        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);   // the battle's step first: step 1 is still pending

        var battleId = $"{run.RunId:D}/f1/c3";
        Assert.Equal("Verified", await worker.ScalarAsync<string>("SELECT status FROM battle_sessions WHERE battle_id = $1", battleId));
        // Spec economy-split E3: no ActionVerified yet, so nothing is written for it at all (no pending row).
        Assert.Equal(0L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger WHERE ref_battle_id = $1", battleId));
        Assert.Equal(0, await WalletAsync(worker, run));   // the wallet is untouched
        Assert.Equal(0L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM completion_marks WHERE battle_id = $1", battleId));

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // the prefix now reaches the battle

        Assert.Equal(3, (await worker.RunStateAsync(run)).VerifiedSeq);
        Assert.Equal("released", await worker.Economy.ScalarAsync<string>("SELECT status FROM wallet_ledger WHERE ref_battle_id = $1", battleId));
        Assert.Equal("warrior", await worker.Economy.ScalarAsync<string>("SELECT character_id FROM wallet_ledger WHERE ref_battle_id = $1", battleId));
        Assert.Equal(10, await WalletAsync(worker, run));
        Assert.Equal(1L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM completion_marks WHERE battle_id = $1", battleId));   // claimed with the payment
        Assert.Equal(await WalletAsync(worker, run),
            await worker.Economy.ScalarAsync<long>("SELECT COALESCE(sum(delta), 0) FROM wallet_ledger WHERE status = 'released' AND player_id = $1", run.PlayerId));
    }

    [Fact]
    public async Task ARejectedStep_NeverPaysALaterBattle_AndArchivesTheTail()
    {
        await using var worker = await CreateAsync(stack);
        worker.StepRunner.Facts = BossFacts;
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2);
        await worker.UploadAsync(run, 3, RunActionTypes.NextFloor, snapshot: true);          // step 1: 1 to 3
        await worker.UploadAsync(run, 4);
        await worker.UploadAsync(run, 5, RunActionTypes.Battle, snapshot: true, floor: 1);   // step 2: 3 to 5, the boss
        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);                               // verified, not reached: unpaid
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.ActionRefused, seq: 2));

        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);                // F4: the earlier step is rejected

        Assert.Equal("rejected", decision.Result);
        var state = await worker.RunStateAsync(run);
        Assert.Equal(("Active", 1, 1, 1), (state.Status, state.Epoch, state.VerifiedSeq, state.LastSeq));   // back to the verified checkpoint
        var battleId = $"{run.RunId:D}/f1/c5";
        Assert.Equal(0L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger WHERE ref_battle_id = $1", battleId));   // nothing to void (F8)
        Assert.Equal(0, await WalletAsync(worker, run));
        Assert.Equal(0L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM completion_marks WHERE battle_id = $1", battleId));
        Assert.Equal(0L, await worker.ScalarAsync<long>("SELECT count(*) FROM battle_sessions WHERE run_id = $1", run.RunId));   // the id is free again
        Assert.Equal(1L, await worker.ScalarAsync<long>("SELECT count(*) FROM battle_sessions_voided WHERE run_id = $1", run.RunId));
        Assert.Equal(4L, await worker.ScalarAsync<long>("SELECT count(*) FROM run_actions_voided WHERE run_id = $1 AND epoch = 0", run.RunId));
        Assert.Equal(1L, await worker.ScalarAsync<long>("SELECT count(*) FROM run_actions WHERE run_id = $1", run.RunId));
        Assert.Equal(["Verified", "Voided", "Voided"], await worker.StringsAsync("SELECT status FROM run_steps WHERE run_id = $1 ORDER BY step_no", run.RunId));
        Assert.Equal(["ActionRefused|false"], await worker.StringsAsync("SELECT reason || '|' || terminal FROM run_rollbacks WHERE run_id = $1", run.RunId));
        Assert.Equal(1, worker.Metrics.Count("rpg.step_mismatches", "reason=ActionRefused"));
    }

    [Fact]
    public async Task AReleasedGem_IsNeverVoided()
    {
        await using var worker = await CreateAsync(stack);
        worker.StepRunner.Facts = BossFacts;
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true);          // step 1: 1 to 2, the boss
        await worker.UploadAsync(run, 3, RunActionTypes.NextFloor, snapshot: true);       // step 2: 2 to 3
        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);
        Assert.Equal(10, await WalletAsync(worker, run));
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.StateHashMismatch, seq: 3));

        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);

        var state = await worker.RunStateAsync(run);
        Assert.Equal(("Active", 1, 2), (state.Status, state.Epoch, state.VerifiedSeq));   // rolled back to the verified battle
        Assert.Equal(10, await WalletAsync(worker, run));
        Assert.Equal("released", await worker.Economy.ScalarAsync<string>("SELECT status FROM wallet_ledger WHERE player_id = $1", run.PlayerId));
    }

    // ---- idempotency and retries (F1, F2, F8, F9, F10, F16) ------------------------------------------------------------

    /// <summary>Spec observability O9, O10: a step job carries its kind (unknown when decided before Runs served the input), and a
    /// rejected step and a rejected battle in it carry error_code 2002.</summary>
    [Fact]
    public async Task Step_metrics_carry_kind_and_error_code()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true);   // step 1: a battle step
        var battle = new ReplayResult(1, $"{run.RunId:D}/f0/c2", ReplayVerdict.Rejected, ReplayErrors.ReplayMismatchCode,
            ReplayErrors.ReplayMismatchName, new ReplayMismatch(MismatchReason.FinalHashMismatch, 2, "tampered"), BattleOutcome.Victory,
            12, new string('d', 64), "fake-engine");
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.ActionRefused, seq: 2, [battle]));

        Assert.Equal("rejected", (await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct)).Result);
        var again = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // decided already: Runs answers before any input

        Assert.Equal(1, worker.Metrics.Count("rpg.step_jobs", "kind=genesis", "result=verified"));
        Assert.Equal(1, worker.Metrics.Count("rpg.step_jobs", "kind=battle", "result=rejected"));
        Assert.Equal(1, worker.Metrics.Count("rpg.step_jobs", "kind=unknown", $"result={again.Result}"));
        Assert.Equal(1, worker.Metrics.Count("rpg.step_mismatches", "error_code=2002", "reason=ActionRefused"));
        Assert.Equal(1, worker.Metrics.Count("rpg.battle_rejections", "error_code=2002", "reason=FinalHashMismatch"));
    }

    [Fact]
    public async Task TheSameJobTwice_OneVerdict_AndTheSecondIsADuplicate()
    {
        await using var worker = await CreateAsync(stack);
        worker.StepRunner.Facts = BossFacts;
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true);

        var first = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);
        var second = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal("verified", first.Result);
        Assert.Equal("duplicate", second.Result);
        Assert.Equal(2, worker.StepRunner.Calls);   // genesis + the one real step; the duplicate never reached Godot
        Assert.Equal(10, await WalletAsync(worker, run));
    }

    [Fact]
    public async Task TwoWorkersAtOnce_OneVerdict_OneRelease()
    {
        await using var worker = await CreateAsync(stack);
        worker.StepRunner.Facts = BossFacts;
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true);
        var arrived = new TaskCompletionSource();
        var calls = 0;
        worker.StepRunner.Handler = async (request, _) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                arrived.TrySetResult();
            }

            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(20));   // both runs finish before either commits
            return worker.StepRunner.Honest(request);
        };

        var results = await Task.WhenAll(worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct), worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct));

        Assert.Equal(["duplicate", "verified"], results.Select(r => r.Result).Order());
        Assert.Equal(10, await WalletAsync(worker, run));
        Assert.Equal(1L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger WHERE player_id = $1", run.PlayerId));
        Assert.Equal(1L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger WHERE status = 'released'"));
    }

    [Fact]
    public async Task ACrashAfterTheCommit_TheRedeliveredStepIsANoOp()
    {
        await using var worker = await CreateAsync(stack);
        worker.StepRunner.Facts = BossFacts;
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true);
        worker.Steps.AfterCommit = () => throw new InvalidOperationException("the worker died before the ack");

        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct));
        worker.Steps.AfterCommit = null;
        var redelivered = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // F2

        Assert.Equal("duplicate", redelivered.Result);
        Assert.Equal(10, await WalletAsync(worker, run));
        Assert.Equal(1L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger WHERE status = 'released'"));
    }

    [Fact]
    public async Task RunnerErrors_RetryOnTheTiers_ThenDeadLetter_AndNeverRollTheRunBack()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Error());

        var decisions = new List<JobDecision>();
        var attempt = 0;   // spec economy-split: the attempt travels on the job's x-attempt header, as a redelivery carries it
        for (var i = 0; i < 5; i++)
        {
            var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct, attempt);
            decisions.Add(decision);
            attempt = decision.Attempt;
        }

        Assert.Equal([5, 30, 120, 120], decisions.Take(4).Select(d => (int)d.Tier!.Delay.TotalSeconds));   // F8
        Assert.All(decisions.Take(4), d => Assert.Equal(JobAction.Retry, d.Action));
        Assert.Equal((JobAction.DeadLetter, "attempts"), (decisions[4].Action, decisions[4].Reason));
        var state = await worker.RunStateAsync(run);
        Assert.Equal(("Active", 0, 1), (state.Status, state.Epoch, state.VerifiedSeq));   // an infrastructure fault is not a cheat
        Assert.Equal("Pending", await Status(worker, run, 1));
        Assert.NotNull(await worker.ScalarAsync<DateTime?>("SELECT dead_lettered_at FROM run_steps WHERE run_id = $1 AND step_no = 1", run.RunId));
        // F8: the floor that step ends stays unverified, so the stairs gate keeps answering 1107 until a human re-drives it.
        Assert.Null(await worker.ScalarAsync<DateTime?>("SELECT verified_at FROM run_floors WHERE run_id = $1 AND floor = 0", run.RunId));
    }

    /// <summary>
    /// F19: a client that sends no pending-battle checkpoint makes one longer step that contains the battle; it still verifies,
    /// with its battle, and the prefix moves over all of it.
    /// </summary>
    [Fact]
    public async Task AStepWithoutAPendingBattleCheckpoint_IsLonger_AndStillVerifies_WithItsBattle()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2);                                          // plain actions, no checkpoint
        await worker.UploadAsync(run, 3);
        await worker.UploadAsync(run, 4, RunActionTypes.Battle, snapshot: true);   // the battle closes the step: 1 to 4

        Assert.Equal(3, await worker.ScalarAsync<int>("SELECT to_seq - from_seq FROM run_steps WHERE run_id = $1 AND step_no = 1", run.RunId));
        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal("verified", decision.Result);
        Assert.Equal(4, (await worker.RunStateAsync(run)).VerifiedSeq);
        Assert.Equal("Verified", await worker.ScalarAsync<string>(
            "SELECT status FROM battle_sessions WHERE run_id = $1 AND run_seq = 4", run.RunId));
        Assert.Equal(3, worker.StepRunner.Requests[^1].Actions.Count);   // one Godot run replays all three actions
    }

    [Fact]
    public async Task AMalformedStep_IsRejectedAfterOneAttempt_NotRetried()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.MalformedRequest));

        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // F7

        Assert.Equal((JobAction.Ack, "malformed"), (decision.Action, decision.Result));
        Assert.Equal(2, worker.StepRunner.Calls);
        Assert.Equal(1, await worker.ScalarAsync<int>("SELECT epoch FROM runs WHERE run_id = $1", run.RunId));   // rolled back like any rejection
        Assert.Equal(1, worker.Metrics.Count("rpg.step_jobs", "result=malformed"));
    }

    [Fact]
    public async Task AWrongRuleset_DeadLettersTheStep_AndLeavesItPending()
    {
        await using var worker = await CreateAsync(stack);
        var run = await worker.SeedRunAsync();

        // F9: the job carries the run's ruleset version (Runs writes it from the run); the worker never reads the run row.
        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 0) with { RulesetVersion = "another-build" }, Ct);

        Assert.Equal((JobAction.DeadLetter, "ruleset"), (decision.Action, decision.Reason));
        Assert.Equal(0, worker.StepRunner.Calls);
        Assert.Equal("Pending", await Status(worker, run, 0));
    }

    [Fact]
    public async Task AStepOfARolledBackEpoch_IsSuperseded_NotRejected()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);
        await worker.ExecuteAsync("UPDATE run_steps SET status = 'Voided' WHERE run_id = $1 AND step_no = 1", run.RunId);

        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // F10

        Assert.Equal(new JobDecision(JobAction.Ack, "superseded"), decision);
        Assert.Equal(1, worker.StepRunner.Calls);   // only the genesis run
        Assert.Equal(1, worker.Metrics.Count("rpg.step_jobs", "result=superseded"));
    }

    /// <summary>Spec economy-split 2.1: Runs answers 404 for a step it does not have, and the job is dropped (no Godot run).</summary>
    [Fact]
    public async Task AJobForAnUnknownStep_IsDropped()
    {
        await using var worker = await CreateAsync(stack);

        var decision = await worker.Steps.ProcessAsync(new VerifyStepJob(Guid.NewGuid(), 0, 7, FakeGodotProcess.Version, DateTimeOffset.UtcNow), Ct);

        Assert.Equal((JobAction.Ack, "not_found"), (decision.Action, decision.Result));
        Assert.Null(decision.Publish);
        Assert.Equal(0, worker.StepRunner.Calls);
    }

    /// <summary>Spec kafka-jobs 5.1: a job the sweeper or a redrive wrote again is timed from that write, not the step's creation.</summary>
    [Fact]
    public async Task PickupDelay_OfARequeuedJob_CountsFromItsRequeue()
    {
        await using var worker = await CreateAsync(stack);
        var run = await worker.SeedRunAsync();
        await worker.ExecuteAsync("UPDATE run_steps SET created_at = now() - interval '2 hours', requeued_at = now() WHERE run_id = $1",
            run.RunId);

        Assert.Equal("verified", (await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct)).Result);

        var pickup = Assert.Single(worker.Metrics.Values("rpg.step_pickup_delay"));
        Assert.InRange(pickup, 0, 600);   // from created_at it would be 7200 s
    }

    [Fact]
    public async Task PostgresDown_PostponesTheStep_WithoutCountingAnAttempt()
    {
        await using var worker = await CreateAsync(stack,
            postgres: "Host=127.0.0.1;Port=1;Database=x;Username=x;Timeout=2;Command Timeout=2");

        var decision = await worker.Steps.ProcessAsync(new VerifyStepJob(Guid.NewGuid(), 0, 0, FakeGodotProcess.Version, DateTimeOffset.UtcNow), Ct,
            attempt: 3);

        Assert.Equal(JobAction.Retry, decision.Action);   // F16
        Assert.Equal(TimeSpan.FromSeconds(30), decision.Tier!.Delay);
        Assert.Equal(3, decision.Attempt);   // kept: the retry header does not start over
    }

    [Fact]
    public async Task EconomysRedisDown_StillVerifiesAndPaysTheStep()
    {
        await using var worker = await CreateAsync(stack, redis: "127.0.0.1:1,abortConnect=false,connectTimeout=500,syncTimeout=500");
        worker.StepRunner.Facts = BossFacts;
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true);

        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // F17

        Assert.Equal("verified", decision.Result);
        Assert.Equal(10, await WalletAsync(worker, run));
        Assert.True(worker.Metrics.Count("rpg.cache_errors") > 0);
    }

    // ---- ending the run (2.3, F13, F20) ---------------------------------------------------------------------------

    [Fact]
    public async Task AWonRun_BecomesWon_OnlyWhenEveryStepUpToTheEndIsVerified()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);   // step 1
        await worker.UploadAsync(run, 3, RunActionTypes.End, snapshot: true);         // step 2: the end
        await worker.ExecuteAsync("UPDATE runs SET status = 'Verifying', end_seq = 3 WHERE run_id = $1", run.RunId);

        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);
        Assert.Equal("Verifying", (await worker.RunStateAsync(run)).Status);   // the end alone is not enough

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal(("Won", 0, 3), ((await worker.RunStateAsync(run)).Status, (await worker.RunStateAsync(run)).Epoch,
            (await worker.RunStateAsync(run)).VerifiedSeq));
        Assert.NotNull(await worker.ScalarAsync<DateTime?>("SELECT ended_at FROM runs WHERE run_id = $1", run.RunId));
        Assert.Equal(1, worker.Metrics.Count("rpg.run_verdicts", "result=won"));
    }

    [Fact]
    public async Task AWinWithARejectedStep_GoesBackToActive_NeverAVictory()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.End, snapshot: true);
        await worker.ExecuteAsync("UPDATE runs SET status = 'Verifying', end_seq = 2 WHERE run_id = $1", run.RunId);
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.NotWon, seq: 2));

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        var state = await worker.RunStateAsync(run);
        Assert.Equal(("Active", 1, 1, 1), (state.Status, state.Epoch, state.VerifiedSeq, state.LastSeq));
        Assert.Null(await worker.ScalarAsync<int?>("SELECT end_seq FROM runs WHERE run_id = $1", run.RunId));
    }

    [Fact]
    public async Task PastTheRollbackLimit_TheRunIsRejected_TheVerifiedPrefixStaysPaid_TheTailNeverPays()
    {
        await using var worker = await CreateAsync(stack);
        worker.StepRunner.Facts = BossFacts;
        var run = await VerifiedStartAsync(worker);
        await worker.ExecuteAsync("UPDATE runs SET rollbacks = 3 WHERE run_id = $1", run.RunId);   // Verify:MaxRollbacks is 3
        await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true);
        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.ActionRefused, seq: 3));
        await worker.UploadAsync(run, 3, RunActionTypes.Battle, snapshot: true, floor: 1);   // a boss win inside the cheated step

        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);   // F20

        var state = await worker.RunStateAsync(run);
        Assert.Equal("Rejected", state.Status);
        Assert.NotNull(await worker.ScalarAsync<DateTime?>("SELECT ended_at FROM runs WHERE run_id = $1", run.RunId));
        Assert.Equal("true", (await worker.StringsAsync("SELECT terminal::text FROM run_rollbacks WHERE run_id = $1", run.RunId)).Single());
        // F20 (the user, 2026-11-09): everything valid up to the invalidation pays, nothing after it ever does. The first battle
        // was inside the verified prefix, so its gems stay released; the battle of the rejected step pays nothing.
        Assert.Equal(10, await WalletAsync(worker, run));
        Assert.Equal(0L, await worker.Economy.ScalarAsync<long>(
            "SELECT count(*) FROM wallet_ledger WHERE ref_battle_id = $1 AND status <> 'voided'", $"{run.RunId:D}/f1/c3"));
    }

    [Fact]
    public async Task ALostRunWithACheatedStep_IsRejected_NotResumed()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);
        await worker.ExecuteAsync("UPDATE runs SET status = 'Lost', ended_at = now() WHERE run_id = $1", run.RunId);
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.StateHashMismatch, seq: 2));

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal("Rejected", (await worker.RunStateAsync(run)).Status);   // a rollback must never bring a finished run back to life
    }

    [Fact]
    public async Task AWinWithNoEndStep_NeverBecomesWon_EvenWithAVerifiedPrefix()
    {
        await using var worker = await CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);   // verified_seq 1: the start matches the anchor
        await worker.ExecuteAsync("UPDATE runs SET status = 'Verifying', end_seq = 1 WHERE run_id = $1", run.RunId);

        var result = await AggregateAsync(worker, run);

        Assert.NotEqual("won", result.Result);   // nothing proved the victory: the end step is what does
        Assert.Equal("Verifying", (await worker.RunStateAsync(run)).Status);
    }

    [Fact]
    public async Task AReplayedBattleAfterARollback_IsPaidOnce_ForTheEpochThatStood()
    {
        await using var worker = await CreateAsync(stack);
        worker.StepRunner.Facts = BossFacts;
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2);
        await worker.UploadAsync(run, 3, RunActionTypes.NextFloor, snapshot: true);          // step 1: 1 to 3
        await worker.UploadAsync(run, 4);
        await worker.UploadAsync(run, 5, RunActionTypes.Battle, snapshot: true, floor: 1);   // step 2: the boss
        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.ActionRefused, seq: 2));
        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // rolled back: the boss was never paid, so nothing is voided (F8)
        worker.StepRunner.Handler = null;

        // The player replays the same floor: the same deterministic battle id, now in epoch 1.
        await worker.UploadAsync(run, 2);
        await worker.UploadAsync(run, 3, RunActionTypes.NextFloor, snapshot: true, epoch: 1);          // step 3
        await worker.UploadAsync(run, 4);
        await worker.UploadAsync(run, 5, RunActionTypes.Battle, snapshot: true, floor: 1, epoch: 1);   // step 4: the same battle id
        await worker.Steps.ProcessAsync(StepJobOf(run, 3, epoch: 1), Ct);
        await worker.Steps.ProcessAsync(StepJobOf(run, 4, epoch: 1), Ct);

        Assert.Equal(["released"], await worker.Economy.StringsAsync(
            "SELECT status FROM wallet_ledger WHERE player_id = $1 ORDER BY status", run.PlayerId));
        Assert.Equal(10, await WalletAsync(worker, run));   // paid once, for the epoch that stood
    }

    [Fact]
    public async Task WhatAPassVerifiedBeforeARejectedStep_IsSettled_AndTheFloorsDigestSurvivesTheRollback()
    {
        await using var worker = await CreateAsync(stack);
        worker.StepRunner.Facts = BossFacts;
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2);
        await worker.UploadAsync(run, 3, RunActionTypes.NextFloor, snapshot: true);          // step 1: 1 to 3, leaves floor 0
        await worker.UploadAsync(run, 4);
        await worker.UploadAsync(run, 5, RunActionTypes.Battle, snapshot: true, floor: 1);   // step 2: 3 to 5, the boss
        await worker.UploadAsync(run, 6);
        await worker.UploadAsync(run, 7, RunActionTypes.NextFloor, snapshot: true, floor: 1);   // step 3: 5 to 7, rejected
        var honest = worker.StepRunner.Handler;
        worker.StepRunner.Handler = (request, _) => Task.FromResult(request.ToSeq switch
        {
            7 => FakeStepRunner.Rejected(StepMismatchReason.ActionRefused, seq: 6),
            3 => FakeStepRunner.Ok(new StepVerdict(ReplayVerdict.Verified, null, null, null, request.StartStateHash!,
                request.Actions[^1].StateHash, null, [],
                JsonDocument.Parse("""{"floor":0,"floorHash":"kept"}""").RootElement.Clone(), "", "fake", DateTimeOffset.UtcNow)),
            _ => worker.StepRunner.Honest(request),
        });
        _ = honest;
        await worker.Steps.ProcessAsync(StepJobOf(run, 3), Ct);   // the rejection arrives first and waits for its turn
        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);   // the boss, waiting for step 1
        Assert.Equal(1, (await worker.RunStateAsync(run)).VerifiedSeq);

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // one pass: steps 1 and 2 verify, then step 3 is found rejected

        var state = await worker.RunStateAsync(run);
        Assert.Equal(("Active", 1, 5, 5), (state.Status, state.Epoch, state.VerifiedSeq, state.LastSeq));   // back to the verified battle
        Assert.NotNull(await worker.ScalarAsync<DateTime?>("SELECT verified_at FROM run_floors WHERE run_id = $1 AND floor = 0", run.RunId));
        Assert.Equal(10, await WalletAsync(worker, run));   // the boss was inside the prefix: released, not left pending
        Assert.Equal("released", await worker.Economy.ScalarAsync<string>("SELECT status FROM wallet_ledger WHERE player_id = $1", run.PlayerId));
        Assert.Equal("kept", await worker.ScalarAsync<string>("SELECT digest->>'floorHash' FROM run_floors WHERE run_id = $1 AND floor = 0", run.RunId));
    }

    /// <summary>A run of <paramref name="player"/> with a verified start, a segment step (1 to 2) left pending and a boss battle step (2 to 3) done: unpaid until the prefix reaches it.</summary>
    private static async Task<SeededRun> RunWithAPendingClearAsync(WorkerHarness worker, Guid player, string status)
    {
        var run = await VerifiedStartAsync(worker, player, status);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);          // step 1, left pending
        await worker.UploadAsync(run, 3, RunActionTypes.Battle, snapshot: true, floor: 1);   // step 2, the boss
        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);
        Assert.Equal(1, (await worker.RunStateAsync(run)).VerifiedSeq);   // the boss step waits for step 1
        return run;
    }

    [Fact]
    public async Task TwoRunsOfOnePlayer_BothWaitingForTheirPrefix_OnlyTheFirstReachedIsPaid()
    {
        await using var worker = await CreateAsync(stack);
        worker.StepRunner.Facts = BossFacts;
        var player = Guid.NewGuid();
        var first = await RunWithAPendingClearAsync(worker, player, "Abandoned");
        var second = await RunWithAPendingClearAsync(worker, player, "Active");
        Assert.Equal(0L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger"));   // spec economy-split E3: nothing held, nobody blocks anybody
        Assert.Equal(0L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM completion_marks"));

        await worker.Steps.ProcessAsync(StepJobOf(second, 1), Ct);   // the second run is verified first: it is paid first
        await worker.Steps.ProcessAsync(StepJobOf(first, 1), Ct);    // the first run's battle finds the mark held

        Assert.Equal(10, await WalletAsync(worker, second));   // one payment for the player, whichever run fought first
        Assert.Equal(["released"], await worker.Economy.StringsAsync("SELECT status FROM wallet_ledger ORDER BY status"));
        Assert.Equal(1L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM completion_marks"));
        Assert.StartsWith(second.RunId.ToString("D"), await worker.Economy.ScalarAsync<string>("SELECT battle_id FROM completion_marks"));
        Assert.Equal(1, worker.Metrics.Count("rpg.economy_payouts", "result=already_marked"));
        Assert.Equal(10, await worker.Economy.ScalarAsync<long>("SELECT COALESCE(sum(gems), 0)::bigint FROM wallets WHERE player_id = $1", player));
    }

    [Fact]
    public async Task ARunWhoseClearIsLaterRejected_NeverBlockedAnotherRunsPayment()
    {
        await using var worker = await CreateAsync(stack);
        worker.StepRunner.Facts = BossFacts;
        var player = Guid.NewGuid();
        var cheated = await RunWithAPendingClearAsync(worker, player, "Abandoned");   // verified, unreached: holds nothing
        var honest = await RunWithAPendingClearAsync(worker, player, "Active");
        await worker.Steps.ProcessAsync(StepJobOf(honest, 1), Ct);                   // the honest clear is paid at once
        Assert.Equal(10, await WalletAsync(worker, honest));

        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.ActionRefused, seq: 2));
        await worker.Steps.ProcessAsync(StepJobOf(cheated, 1), Ct);                  // the other run's earlier step is rejected

        Assert.Equal(10, await WalletAsync(worker, honest));
        Assert.Equal(["released"], await worker.Economy.StringsAsync("SELECT status FROM wallet_ledger ORDER BY status"));
        Assert.Equal(1L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM completion_marks"));
    }

    [Fact]
    public async Task AGenesisTheServerCouldNotRebuild_EndsTheRun_NotLeavesItStuck()
    {
        await using var worker = await CreateAsync(stack);
        var run = await worker.SeedRunAsync();
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.MalformedRequest));

        var decision = await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct);

        Assert.Equal("malformed", decision.Result);
        Assert.Equal("Rejected", (await worker.RunStateAsync(run)).Status);
        Assert.Equal(["MalformedRequest|true"], await worker.StringsAsync("SELECT reason || '|' || terminal FROM run_rollbacks WHERE run_id = $1", run.RunId));
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    /// <summary>What the API does inside the upload transaction that stores seq 1: the aggregator alone.</summary>
    private static async Task<Rpg.GameServerApi.Runs.AggregateResult> AggregateAsync(WorkerHarness worker, SeededRun run)
    {
        await using var connection = await worker.Data.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var result = await Rpg.GameServerApi.Runs.RunAggregator.RunAsync(connection, transaction, run.RunId,
            new Rpg.GameServerApi.Runs.RunVerifyOptions(), DateTimeOffset.UtcNow, Ct);
        await transaction.CommitAsync(Ct);
        return result;
    }
}
