using System.Text.Json;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Verification;
using Rpg.VerifierWorker.Tests.Infrastructure;
using static Rpg.VerifierWorker.Tests.Infrastructure.WorkerHarness;

namespace Rpg.VerifierWorker.Tests;

/// <summary>
/// Spec game-analytics 6.2, the worker half: the facts the aggregator writes in the step verdict's transaction (G10, G22):
/// <c>PrefixAdvanced</c> and one outbox row of <c>ActionVerified</c> per advance, <c>FloorVerified</c>, <c>RunRolledBack</c>,
/// <c>RunEnded</c> (G19), <c>RunVerified</c> with its party moves, idempotence, and the invariants of G14 the verified stream
/// rests on. Each harness has a database of its own, so the outbox holds this test's facts only.
/// </summary>
[Collection(StackCollection.Name)]
public class RunFactTests(Stack stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<SeededRun> VerifiedStartAsync(WorkerHarness worker, string status = "Active")
    {
        var run = await worker.SeedRunAsync(status);
        await worker.UploadAsync(run, 1, RunActionTypes.StartRun, snapshot: true, hash: FakeStepRunner.GenesisHash);
        Assert.Equal("verified", (await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct)).Result);
        return run;
    }

    /// <summary>Every envelope of <paramref name="type"/> in the outbox, rows in insert order, a row's array flattened.</summary>
    private static async Task<List<JsonElement>> FactsAsync(WorkerHarness worker, string type)
    {
        var facts = new List<JsonElement>();
        foreach (var row in await worker.StringsAsync("SELECT payload::text FROM outbox WHERE type = $1 ORDER BY seq", type))
        {
            var element = JsonDocument.Parse(row).RootElement.Clone();
            facts.AddRange(element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [element]);
        }

        return facts;
    }

    private static Task<long> FactRowsAsync(WorkerHarness worker) =>
        worker.ScalarAsync<long>("SELECT count(*) FROM outbox WHERE topic <> 'verify.steps'");

    private static async Task AggregateAgainAsync(WorkerHarness worker, SeededRun run)
    {
        await using var connection = await worker.Data.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await Rpg.Economy.RunAggregator.RunAsync(connection, transaction, run.RunId, new Rpg.Economy.RunVerifyOptions(),
            DateTimeOffset.UtcNow, Ct);
        await transaction.CommitAsync(Ct);
    }

    private static int Int(JsonElement envelope, string field) => envelope.GetProperty("payload").GetProperty(field).GetInt32();

    /// <summary>An honest verifier whose own state at the step's end has the run in <paramref name="status"/> (spec hash-id-lists H12).</summary>
    private static Func<StepRequest, CancellationToken, Task<StepRun>> EndingWithRun(WorkerHarness worker, string status) =>
        (request, _) => Task.FromResult(FakeStepRunner.Ok(worker.StepRunner.Honest(request).Verdict! with
        {
            EndSnapshot = JsonDocument.Parse($$$"""{"schemaVersion":1,"run":{"status":"{{{status}}}"}}""").RootElement.Clone(),
        }));

    private static Func<StepRequest, CancellationToken, Task<StepRun>> RejectStepEndingAt(WorkerHarness worker, int toSeq) =>
        (request, _) => Task.FromResult(request.ToSeq == toSeq
            ? FakeStepRunner.Rejected(StepMismatchReason.StateHashMismatch, seq: toSeq)
            : worker.StepRunner.Honest(request));

    // ---- the verified stream (G22) ---------------------------------------------------------------------------------

    [Fact]
    public async Task APrefixAdvance_IsOneRowOfVerifiedActions_EveryActionOnce_AndAPassRunAgainWritesNothing()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2);
        await worker.UploadAsync(run, 3, RunActionTypes.Battle, snapshot: true);     // step 1: 1 to 3
        await worker.UploadAsync(run, 4);
        await worker.UploadAsync(run, 5, RunActionTypes.NextFloor, snapshot: true);  // step 2: 3 to 5, leaves floor 0

        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);   // waits for step 1: nothing verified, no fact
        Assert.Equal([1], (await FactsAsync(worker, FactTypes.PrefixAdvanced)).Select(f => Int(f, "verifiedSeq")));
        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // one pass: 1 to 5

        Assert.Equal([1, 5], (await FactsAsync(worker, FactTypes.PrefixAdvanced)).Select(f => Int(f, "verifiedSeq")));
        Assert.Equal([FactIds.VerifiedRow(run.RunId, 1, 1).ToString(), FactIds.VerifiedRow(run.RunId, 2, 5).ToString()],
            await worker.StringsAsync("SELECT id::text FROM outbox WHERE type = $1 ORDER BY seq", FactTypes.ActionVerified));
        var verified = await FactsAsync(worker, FactTypes.ActionVerified);
        Assert.Equal([1, 2, 3, 4, 5], verified.Select(f => Int(f, "seq")));
        Assert.Equal(verified.Select(f => FactIds.Verified(run.RunId, Int(f, "seq")).ToString()),
            verified.Select(f => f.GetProperty("eventId").GetString()));
        Assert.Equal("fixture.encounter.duel", verified[2].GetProperty("payload").GetProperty("action").GetProperty("battle")
            .GetProperty("conditions").GetProperty("encounterId").GetString());   // the battle travels with its action
        Assert.Equal([run.PlayerId.ToString("D")], (await worker.StringsAsync(
            "SELECT DISTINCT key FROM outbox WHERE topic <> 'verify.steps'")));   // keyed by player
        var floor = Assert.Single(await FactsAsync(worker, FactTypes.FloorVerified));
        Assert.Equal((0, 5), (Int(floor, "floor"), Int(floor, "endSeq")));

        var rows = await FactRowsAsync(worker);
        await AggregateAgainAsync(worker, run);
        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // a redelivered job
        Assert.Equal(rows, await FactRowsAsync(worker));
    }

    [Fact]
    public async Task ARollbackInTheSamePass_PublishesOnlyTheAdvancedPart()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2);
        await worker.UploadAsync(run, 3, RunActionTypes.NextFloor, snapshot: true);   // step 1: 1 to 3
        await worker.UploadAsync(run, 4);
        await worker.UploadAsync(run, 5, RunActionTypes.NextFloor, snapshot: true, floor: 1);   // step 2: rejected
        worker.StepRunner.Handler = RejectStepEndingAt(worker, 5);

        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);
        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);   // advances to 3, then meets the rejected step

        Assert.Equal([1, 2, 3], (await FactsAsync(worker, FactTypes.ActionVerified)).Select(f => Int(f, "seq")));
        var rollback = Assert.Single(await FactsAsync(worker, FactTypes.RunRolledBack));
        Assert.Equal((1, 3, false), (Int(rollback, "epoch"), Int(rollback, "rollbackToSeq"),
            rollback.GetProperty("payload").GetProperty("terminal").GetBoolean()));
        Assert.Equal(FactIds.Rollback(run.RunId, 1).ToString(), rollback.GetProperty("eventId").GetString());
        Assert.Empty(await FactsAsync(worker, FactTypes.RunEnded));   // rolled back, not ended
        Assert.Empty(await FactsAsync(worker, FactTypes.RunVerified));
    }

    [Fact]
    public async Task AVerifiedWin_IsRunEndedWon_AndOneRunVerified_WithItsPartyMoves()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true);
        await worker.UploadAsync(run, 3, RunActionTypes.Battle, snapshot: true);
        await worker.UploadAsync(run, 4, RunActionTypes.End, snapshot: true);   // the end step
        await worker.ExecuteAsync("UPDATE runs SET status = 'Verifying', end_seq = 4 WHERE run_id = $1", run.RunId);
        // Two more log entries on one battle: a One More action and an ult interrupt are entries like any other.
        await worker.ExecuteAsync(
            """
            UPDATE battle_sessions SET action_log = jsonb_set(action_log, '{actions}',
              action_log->'actions' || '[{"turn":1,"actor":"P1","ability":"Ability.Attack","target":"E1","extra":true},
                                         {"turn":1,"actor":"P1","ability":"Ability.Ult","target":"E1","interrupt":true}]'::jsonb)
            WHERE run_id = $1 AND run_seq = 3
            """, run.RunId);

        foreach (var step in new[] { 3, 1, 2 })
        {
            await worker.Steps.ProcessAsync(StepJobOf(run, step), Ct);
        }

        Assert.Equal("Won", (await worker.RunStateAsync(run)).Status);
        var ended = Assert.Single(await FactsAsync(worker, FactTypes.RunEnded));
        Assert.Equal("Won", ended.GetProperty("payload").GetProperty("status").GetString());
        var verified = Assert.Single(await FactsAsync(worker, FactTypes.RunVerified));
        Assert.Equal(("Won", 4, 4L), (verified.GetProperty("payload").GetProperty("status").GetString(), Int(verified, "lastSeq"),
            verified.GetProperty("payload").GetProperty("partyMoves").GetInt64()));
        Assert.Equal(FactIds.RunVerified(run.RunId).ToString(), verified.GetProperty("eventId").GetString());

        var rows = await FactRowsAsync(worker);
        await AggregateAgainAsync(worker, run);
        Assert.Equal(rows, await FactRowsAsync(worker));
    }

    /// <summary>G17, G22: party moves count the live battles only; a voided battle is not counted, its replay is, once.</summary>
    [Fact]
    public async Task PartyMoves_LeaveOutVoidedBattles_AndCountTheReplayedOnesOnce()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true);   // step 1
        await worker.UploadAsync(run, 3, RunActionTypes.Battle, snapshot: true);   // step 2: rejected
        worker.StepRunner.Handler = RejectStepEndingAt(worker, 3);
        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);
        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);
        Assert.Equal((1, 2), ((await worker.RunStateAsync(run)).Epoch, (await worker.RunStateAsync(run)).VerifiedSeq));

        worker.StepRunner.Handler = null;
        var replayed = await worker.UploadAsync(run, 3, RunActionTypes.Battle, snapshot: true, epoch: 1);
        var end = await worker.UploadAsync(run, 4, RunActionTypes.End, snapshot: true, epoch: 1);
        await worker.ExecuteAsync("UPDATE runs SET status = 'Verifying', end_seq = 4 WHERE run_id = $1", run.RunId);
        await worker.Steps.ProcessAsync(StepJobOf(run, replayed!.Value, epoch: 1), Ct);
        await worker.Steps.ProcessAsync(StepJobOf(run, end!.Value, epoch: 1), Ct);

        Assert.Equal("Won", (await worker.RunStateAsync(run)).Status);
        Assert.Equal(1L, await worker.ScalarAsync<long>("SELECT count(*) FROM battle_sessions_voided WHERE run_id = $1", run.RunId));
        var verified = Assert.Single(await FactsAsync(worker, FactTypes.RunVerified));
        Assert.Equal(2L, verified.GetProperty("payload").GetProperty("partyMoves").GetInt64());
        // The replayed seq 3 is verified once, in the new epoch.
        Assert.Equal([1, 2, 3, 4], (await FactsAsync(worker, FactTypes.ActionVerified)).Select(f => Int(f, "seq")));
        Assert.Equal(1, Int((await FactsAsync(worker, FactTypes.ActionVerified))[2], "epoch"));
    }

    // ---- end statuses (G19) and the shared check ------------------------------------------------------------------

    [Fact]
    public async Task ALostRunRejectedLater_HasTwoRunEnded_LostThenRejected_AndIsNeverVerified()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.End, snapshot: true);
        await worker.ExecuteAsync("UPDATE runs SET status = 'Lost', ended_at = now() WHERE run_id = $1", run.RunId);
        await InTransactionAsync(worker, (c, t) => RunFacts.RunEndedAsync(c, t, run.RunId, DateTimeOffset.UtcNow, Ct));   // the end endpoint's
        worker.StepRunner.Handler = RejectStepEndingAt(worker, 2);

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);

        Assert.Equal("Rejected", (await worker.RunStateAsync(run)).Status);
        var ended = await FactsAsync(worker, FactTypes.RunEnded);
        Assert.Equal(["Lost", "Rejected"], ended.Select(f => f.GetProperty("payload").GetProperty("status").GetString()));
        Assert.Equal([FactIds.Ended(run.RunId, "Lost").ToString(), FactIds.Ended(run.RunId, "Rejected").ToString()],
            ended.Select(f => f.GetProperty("eventId").GetString()));
        Assert.True(Assert.Single(await FactsAsync(worker, FactTypes.RunRolledBack)).GetProperty("payload").GetProperty("terminal").GetBoolean());
        Assert.Empty(await FactsAsync(worker, FactTypes.RunVerified));
    }

    [Fact]
    public async Task ALostRun_IsVerifiedWhenItsLastStepEntersThePrefix_Once()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.NextFloor, snapshot: true);
        await worker.UploadAsync(run, 3, RunActionTypes.End, snapshot: true, floor: 1);
        await worker.ExecuteAsync("UPDATE runs SET status = 'Lost', ended_at = now() WHERE run_id = $1", run.RunId);
        worker.StepRunner.Handler = EndingWithRun(worker, "Lost");   // spec run-verify 2.6: the replay ended the run Lost

        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);
        Assert.Empty(await FactsAsync(worker, FactTypes.RunVerified));   // seq 3 not verified yet
        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);

        var verified = Assert.Single(await FactsAsync(worker, FactTypes.RunVerified));
        Assert.Equal(("Lost", 3), (verified.GetProperty("payload").GetProperty("status").GetString(), Int(verified, "lastSeq")));
        await InTransactionAsync(worker, (c, t) => RunFacts.RunVerifiedIfCompleteAsync(c, t, run.RunId, DateTimeOffset.UtcNow, Ct));
        Assert.Single(await FactsAsync(worker, FactTypes.RunVerified));   // the shared check again: the same id, no new row
    }

    /// <summary>
    /// A death (spec run-verify 2.6, user 2026-12-05): the client uploads a Lost run's `end` with its actions, without a
    /// snapshot; the server cuts a final segment step from the last checkpoint through it, and once that step is verified with
    /// the verifier's own state there Lost, the run is a verified run. A battle death (the final step holds only the end) and an
    /// event or field death (the final step replays the dying actions too), each in both orders: the final step verified before
    /// the earlier one, and after it.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ADeath_IsAVerifiedRun_OnceItsFinalStepIsVerified(bool battleDeath, bool finalFirst)
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        var first = (await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true))!.Value;   // a checkpoint
        var endSeq = 3;
        if (!battleDeath)
        {
            await worker.UploadAsync(run, 3, "enter_room");
            await worker.UploadAsync(run, 4, "choose");   // the event's choice that kills the party
            endSeq = 5;
        }

        var final = (await worker.UploadAsync(run, endSeq, RunActionTypes.End))!.Value;   // no snapshot: a final step all the same
        await worker.ExecuteAsync("UPDATE runs SET status = 'Lost', ended_at = now() WHERE run_id = $1", run.RunId);
        Assert.Equal("segment", await worker.ScalarAsync<string>(
            "SELECT kind FROM run_steps WHERE run_id = $1 AND step_no = $2 AND from_seq = 2 AND to_seq = $3", run.RunId, final, endSeq));
        worker.StepRunner.Handler = (request, ct) => request.ToSeq == endSeq
            ? EndingWithRun(worker, "Lost")(request, ct)
            : EndingWithRun(worker, "Active")(request, ct);

        foreach (var step in finalFirst ? new[] { final, first } : [first, final])
        {
            await worker.Steps.ProcessAsync(StepJobOf(run, step), Ct);
        }

        Assert.Equal(("Lost", endSeq), ((await worker.RunStateAsync(run)).Status, (await worker.RunStateAsync(run)).VerifiedSeq));
        Assert.Equal(Enumerable.Range(1, endSeq), (await FactsAsync(worker, FactTypes.ActionVerified)).Select(f => Int(f, "seq")));
        var verified = Assert.Single(await FactsAsync(worker, FactTypes.RunVerified));
        Assert.Equal(("Lost", endSeq), (verified.GetProperty("payload").GetProperty("status").GetString(), Int(verified, "lastSeq")));
    }

    /// <summary>
    /// An end sent with the party alive (user, 2026-12-05): the replay of the final step reaches a state that is not Lost, so the
    /// end's claimed hash (which covers the status) does not match: the step is rejected, and a rejected step of an ended run
    /// ends it Rejected (G19: RunEnded Lost, then Rejected), never a verified run. Both orders.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEndSentWithThePartyAlive_IsRejected(bool finalFirst)
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        var first = (await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true))!.Value;   // a battle the party won
        var final = (await worker.UploadAsync(run, 3, RunActionTypes.End))!.Value;
        await worker.ExecuteAsync("UPDATE runs SET status = 'Lost', ended_at = now() WHERE run_id = $1", run.RunId);
        await InTransactionAsync(worker, (c, t) => RunFacts.RunEndedAsync(c, t, run.RunId, DateTimeOffset.UtcNow, Ct));   // the upload's
        worker.StepRunner.Handler = RejectStepEndingAt(worker, 3);

        foreach (var step in finalFirst ? new[] { final, first } : [first, final])
        {
            await worker.Steps.ProcessAsync(StepJobOf(run, step), Ct);
        }

        Assert.Equal(("Rejected", 2), ((await worker.RunStateAsync(run)).Status, (await worker.RunStateAsync(run)).VerifiedSeq));
        Assert.Equal(["Lost", "Rejected"], (await FactsAsync(worker, FactTypes.RunEnded))
            .Select(f => f.GetProperty("payload").GetProperty("status").GetString()));
        Assert.Empty(await FactsAsync(worker, FactTypes.RunVerified));
    }

    /// <summary>
    /// The cover rule's own guard: a verified final step of a Lost run whose verifier state is not Lost (or was never kept) does
    /// not cover the end; the run stays unverified. (The claimed hash covers the status, so a real verifier cannot verify it.)
    /// </summary>
    [Theory]
    [InlineData("Active")]
    [InlineData(null)]
    public async Task AVerifiedFinalStepWithoutALostState_DoesNotCoverTheEnd(string? replayedStatus)
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        var first = (await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true))!.Value;
        var final = (await worker.UploadAsync(run, 3, RunActionTypes.End))!.Value;
        await worker.ExecuteAsync("UPDATE runs SET status = 'Lost', ended_at = now() WHERE run_id = $1", run.RunId);
        if (replayedStatus is { } status)
        {
            worker.StepRunner.Handler = EndingWithRun(worker, status);
        }

        await worker.Steps.ProcessAsync(StepJobOf(run, first), Ct);
        await worker.Steps.ProcessAsync(StepJobOf(run, final), Ct);

        Assert.Equal(("Lost", 2), ((await worker.RunStateAsync(run)).Status, (await worker.RunStateAsync(run)).VerifiedSeq));
        Assert.Empty(await FactsAsync(worker, FactTypes.RunVerified));
    }

    /// <summary>An active run's last action without a step stays unverified: only a checkpoint or a queued end closes a step.</summary>
    [Fact]
    public async Task AnActiveRunsLastActionWithoutAStep_StaysUnverified()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true);
        await worker.UploadAsync(run, 3);   // an enter_room, no snapshot
        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);
        await AggregateAgainAsync(worker, run);

        Assert.Equal(2, (await worker.RunStateAsync(run)).VerifiedSeq);
        Assert.Empty(await FactsAsync(worker, FactTypes.RunVerified));
    }

    /// <summary>
    /// I3 for a run abandoned before any upload (0 of 0 actions): it is a verified run only once its genesis step is, because
    /// that step can still be rejected. The window: the player abandons while the genesis replay runs (the worker voids the
    /// genesis of a run already ended with no upload, so only this window decides it). The abandon endpoint's own check
    /// (G22) runs inside it and must not write RunVerified.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEmptyRunAbandonedDuringItsGenesisReplay_IsVerifiedOnlyByAVerifiedGenesis(bool genesisVerified)
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await worker.SeedRunAsync();
        worker.StepRunner.Handler = async (request, _) =>
        {
            await worker.ExecuteAsync("UPDATE runs SET status = 'Abandoned', ended_at = now() WHERE run_id = $1", run.RunId);
            await InTransactionAsync(worker, (c, t) => RunFacts.RunVerifiedIfCompleteAsync(c, t, run.RunId, DateTimeOffset.UtcNow, Ct));
            return genesisVerified ? worker.StepRunner.Honest(request) : FakeStepRunner.Rejected(StepMismatchReason.MalformedRequest);
        };

        await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct);

        if (genesisVerified)
        {
            Assert.Equal("Abandoned", (await worker.RunStateAsync(run)).Status);
            var verified = Assert.Single(await FactsAsync(worker, FactTypes.RunVerified));
            Assert.Equal(("Abandoned", 0), (verified.GetProperty("payload").GetProperty("status").GetString(), Int(verified, "lastSeq")));
        }
        else
        {
            Assert.Equal("Rejected", (await worker.RunStateAsync(run)).Status);
            Assert.Equal(["Rejected"], (await FactsAsync(worker, FactTypes.RunEnded)).Select(f => f.GetProperty("payload").GetProperty("status").GetString()));
            Assert.Empty(await FactsAsync(worker, FactTypes.RunVerified));   // never a verified run that is then rejected
        }
    }

    /// <summary>The ordinary case: an empty run abandoned before its genesis job ran. The job is voided (run_gone), so the run
    /// is never verified; it was never played, and its RunEnded (Abandoned) is what the boards read.</summary>
    [Fact]
    public async Task AnEmptyRunAbandonedBeforeItsGenesisJob_IsNeverVerified()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await worker.SeedRunAsync("Abandoned");

        await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct);
        await InTransactionAsync(worker, (c, t) => RunFacts.RunVerifiedIfCompleteAsync(c, t, run.RunId, DateTimeOffset.UtcNow, Ct));

        Assert.Equal("Voided", await worker.ScalarAsync<string>("SELECT status FROM run_steps WHERE run_id = $1 AND step_no = 0", run.RunId));
        Assert.Empty(await FactsAsync(worker, FactTypes.RunVerified));
    }

    [Theory]
    [InlineData("Won", true)]       // a legacy run was never verified
    [InlineData("Rejected", false)]
    [InlineData("Active", false)]
    [InlineData("Verifying", false)]
    public async Task RunVerified_IsNeverWritten_ForALegacyRejectedOrUnfinishedRun(string status, bool legacy)
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await worker.SeedRunAsync(status, lastSeq: 0);
        await worker.ExecuteAsync("UPDATE runs SET legacy = $2 WHERE run_id = $1", run.RunId, legacy);

        await InTransactionAsync(worker, (c, t) => RunFacts.RunVerifiedIfCompleteAsync(c, t, run.RunId, DateTimeOffset.UtcNow, Ct));

        Assert.Empty(await FactsAsync(worker, FactTypes.RunVerified));
    }

    // ---- G14 invariants ----------------------------------------------------------------------------------------------

    /// <summary>
    /// G14 over random verdict orders with rejections: (I1) verified_seq never decreases; (I2) every rollback goes back to the
    /// verified_seq of its moment (a rollback never moves it); (I3) once the prefix reached the last seq, no later rollback.
    /// With <paramref name="death"/> the run ends in an event death whose final step (spec run-verify 2.6, no snapshot) takes
    /// part in the random order and rejections: it ends Lost and verified when nothing is rejected, else Rejected (G19).
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(5, true)]
    [InlineData(6, true)]
    public async Task TheVerifiedPrefix_NeverDecreases_RollbacksGoBackExactlyToIt_AndAVerifiedRunIsNeverRejected(int seed, bool death)
    {
        var random = new Random(seed);
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        var steps = new List<int>();
        for (var seq = 2; seq <= 13; seq++)
        {
            if (await worker.UploadAsync(run, seq, snapshot: seq % 2 == 1) is { } step)
            {
                steps.Add(step);   // checkpoints at 3, 5, ..., 13: steps 1 to 6
            }
        }

        if (death)
        {
            await worker.UploadAsync(run, 14, "choose");   // the choice that kills the party
            steps.Add((await worker.UploadAsync(run, 15, RunActionTypes.End))!.Value);   // step 7: 13 to 15, no snapshot
            await worker.ExecuteAsync("UPDATE runs SET status = 'Lost', ended_at = now() WHERE run_id = $1", run.RunId);
        }

        var rejected = steps.Where(_ => random.NextDouble() < 0.3).Select(s => 2 * s + 1).ToHashSet();   // their to_seq
        worker.StepRunner.Handler = (request, ct) => rejected.Contains(request.ToSeq)
            ? Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.StateHashMismatch, seq: request.ToSeq))
            : death && request.ToSeq == 15 ? EndingWithRun(worker, "Lost")(request, ct)
            : Task.FromResult(worker.StepRunner.Honest(request));
        var verifiedBefore = (await worker.RunStateAsync(run)).VerifiedSeq;
        var reachedTheEnd = false;
        foreach (var step in steps.OrderBy(_ => random.Next()))
        {
            var rollbacksBefore = await worker.ScalarAsync<long>("SELECT count(*) FROM run_rollbacks WHERE run_id = $1", run.RunId);
            await worker.Steps.ProcessAsync(StepJobOf(run, step), Ct);
            var state = await worker.RunStateAsync(run);
            Assert.True(state.VerifiedSeq >= verifiedBefore, $"I1: {verifiedBefore} -> {state.VerifiedSeq}");
            var newRollbacks = await worker.IntsAsync(
                "SELECT rollback_to_seq FROM run_rollbacks WHERE run_id = $1 ORDER BY epoch OFFSET $2", run.RunId, rollbacksBefore);
            Assert.All(newRollbacks, to => Assert.Equal(state.VerifiedSeq, to));   // I2
            Assert.False(reachedTheEnd && newRollbacks.Count > 0, "I3: a fully verified run was rolled back");
            reachedTheEnd |= state.VerifiedSeq >= state.LastSeq;
            verifiedBefore = state.VerifiedSeq;
        }

        if (reachedTheEnd)
        {
            // I3: every job again, each now claiming a mismatch: nothing pending is left to reject.
            worker.StepRunner.Handler = (request, _) =>
                Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.StateHashMismatch, seq: request.ToSeq));
            var rollbacks = await worker.ScalarAsync<long>("SELECT count(*) FROM run_rollbacks WHERE run_id = $1", run.RunId);
            foreach (var step in steps)
            {
                await worker.Steps.ProcessAsync(StepJobOf(run, step), Ct);
            }

            Assert.Equal(rollbacks, await worker.ScalarAsync<long>("SELECT count(*) FROM run_rollbacks WHERE run_id = $1", run.RunId));
        }

        if (death)
        {
            var final = await worker.RunStateAsync(run);
            Assert.Equal(rejected.Count == 0 ? ("Lost", 15) : ("Rejected", final.VerifiedSeq), (final.Status, final.VerifiedSeq));
            Assert.Equal(rejected.Count == 0 ? 1 : 0, (await FactsAsync(worker, FactTypes.RunVerified)).Count);
        }

        // The facts agree with the table: every verified seq once, PrefixAdvanced never going down.
        var prefixes = (await FactsAsync(worker, FactTypes.PrefixAdvanced)).Select(f => Int(f, "verifiedSeq")).ToList();
        Assert.Equal(prefixes.Order(), prefixes);
        Assert.Equal(Enumerable.Range(1, (await worker.RunStateAsync(run)).VerifiedSeq),
            (await FactsAsync(worker, FactTypes.ActionVerified)).Select(f => Int(f, "seq")));
    }

    private static async Task InTransactionAsync(WorkerHarness worker,
        Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, Task> write)
    {
        await using var connection = await worker.Data.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await write(connection, transaction);
        await transaction.CommitAsync(Ct);
    }
}
