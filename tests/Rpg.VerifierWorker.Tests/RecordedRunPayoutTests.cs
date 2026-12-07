using System.Text.Json;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Economy;
using Rpg.Contracts.Runs;
using Rpg.VerifierWorker.Tests.Infrastructure;
using static Rpg.VerifierWorker.Tests.Infrastructure.WorkerHarness;

namespace Rpg.VerifierWorker.Tests;

/// <summary>
/// Spec economy-split 6 (PR 3, moved from PR 2): one recorded set of runs played through the step pipeline, and the money tables
/// it leaves dumped with ids and timestamps taken out. The golden (<c>golden/recorded_run_payouts.json</c>) was written by the
/// pending path (pending rows released when the verified prefix reached them) before it was deleted; the payouts from verified
/// facts (E3) must leave exactly the same wallets, marks and paid ledger rows. Rows the old path wrote only to void them
/// (<c>voided</c>) are not compared: the new path never writes them.
/// <para>The set: a boss and a completion paid out of order (the later step verified first), a battle rolled back and
/// replayed in the next epoch (same battle id, paid once), a second run of the same player (one character already marked, one
/// new), a run rejected after its boss step verified (nothing paid), a defeat, and a boss with no rule.</para>
/// Regenerate (only on purpose): <c>RPG_UPDATE_GOLDENS=1</c>.
/// </summary>
[Collection(StackCollection.Name)]
public class RecordedRunPayoutTests(Stack stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string GoldenPath = Path.Combine(RepoRoot(), "tests", "Rpg.VerifierWorker.Tests", "golden",
        "recorded_run_payouts.json");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found above the test output.");
    }

    /// <summary>What each battle of the set reports, by its seq-derived id suffix (<c>/f{floor}/c{seq}</c>) and run.</summary>
    private readonly Dictionary<string, (BattleFacts? Facts, BattleOutcome Outcome)> _battles = [];

    [Fact]
    public async Task TheRecordedRuns_PayTheSameAsThePendingPath()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        await worker.PutChallengeAsync("event.flawless", 1, 25);
        worker.StepRunner.Handler = (request, _) => Task.FromResult(Replay(worker, request));
        var labels = new Dictionary<Guid, string>();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        labels[alice] = "alice";
        labels[bob] = "bob";

        // ---- alice, run 1: steps verified out of order, a rollback and a replay in epoch 1 ------------------------------------
        var a1 = await VerifiedStartAsync(worker, alice);
        labels[a1.RunId] = "a1";
        await worker.UploadAsync(a1, 2, RunActionTypes.Battle, snapshot: true);                      // step 1: the lich
        Battle(a1, 0, 2, new BattleFacts("enc.lich", ["boss.lich"], ["warrior", "cleric"]));
        await worker.UploadAsync(a1, 3, RunActionTypes.NextFloor, snapshot: true);                   // step 2
        await worker.UploadAsync(a1, 4, RunActionTypes.Battle, snapshot: true, floor: 1);            // step 3: a completion
        Battle(a1, 1, 4, new BattleFacts("enc.trial", [], ["warrior", "cleric"], [new CompletionFact("event.flawless")]));
        await worker.UploadAsync(a1, 5, RunActionTypes.Battle, snapshot: true, floor: 1);            // step 4: the golem
        Battle(a1, 1, 5, new BattleFacts("enc.golem", ["boss.golem"], ["warrior", "cleric"]));

        await ProcessAsync(worker, a1, 3);   // the completion first: waits for steps 1 and 2
        await ProcessAsync(worker, a1, 1);
        await ProcessAsync(worker, a1, 2);   // the prefix reaches seq 4 now
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.StateHashMismatch, seq: 5));
        await ProcessAsync(worker, a1, 4);   // the golem's step rejected: back to seq 4, epoch 1
        worker.StepRunner.Handler = (request, _) => Task.FromResult(Replay(worker, request));
        Assert.Equal(("Active", 1, 4), Short(await worker.RunStateAsync(a1)));
        var replayed = await worker.UploadAsync(a1, 5, RunActionTypes.Battle, snapshot: true, floor: 1, epoch: 1);
        await worker.Steps.ProcessAsync(StepJobOf(a1, replayed!.Value, epoch: 1), Ct);               // the same golem, epoch 1
        await worker.DrainPayoutsAsync(Ct);

        // ---- alice, run 2: the lich again with the warrior (marked) and a mage (new) ------------------------------------------
        await worker.ExecuteAsync("UPDATE runs SET status = 'Abandoned', ended_at = now() WHERE run_id = $1", a1.RunId);   // one Active run
        var a2 = await VerifiedStartAsync(worker, alice);
        labels[a2.RunId] = "a2";
        await worker.UploadAsync(a2, 2, RunActionTypes.Battle, snapshot: true);
        Battle(a2, 0, 2, new BattleFacts("enc.lich", ["boss.lich"], ["warrior", "mage"]));
        await ProcessAsync(worker, a2, 1);

        // ---- bob: a boss verified in a run that is then rejected, a defeat, a boss without a rule --------------------------------
        var b1 = await VerifiedStartAsync(worker, bob, "Abandoned");
        labels[b1.RunId] = "b1";
        await worker.UploadAsync(b1, 2, RunActionTypes.NextFloor, snapshot: true);                   // step 1
        await worker.UploadAsync(b1, 3, RunActionTypes.Battle, snapshot: true, floor: 1);            // step 2: the lich
        Battle(b1, 1, 3, new BattleFacts("enc.lich", ["boss.lich"], ["rogue"]));
        await ProcessAsync(worker, b1, 2);   // verified, but waiting for step 1
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.ActionRefused, seq: 2));
        await ProcessAsync(worker, b1, 1);   // rejected: an ended run cannot roll back, it is Rejected
        worker.StepRunner.Handler = (request, _) => Task.FromResult(Replay(worker, request));
        Assert.Equal("Rejected", (await worker.RunStateAsync(b1)).Status);

        var b2 = await VerifiedStartAsync(worker, bob);
        labels[b2.RunId] = "b2";
        await worker.UploadAsync(b2, 2, RunActionTypes.Battle, snapshot: true);                      // a defeat by the lich
        Battle(b2, 0, 2, new BattleFacts("enc.lich", ["boss.lich"], ["rogue"]), BattleOutcome.Defeat);
        await worker.UploadAsync(b2, 3, RunActionTypes.Battle, snapshot: true);                      // a boss with no rule
        Battle(b2, 0, 3, new BattleFacts("enc.wraith", ["boss.wraith"], ["rogue"]));
        await worker.UploadAsync(b2, 4, RunActionTypes.Battle, snapshot: true);                      // the golem: pays
        Battle(b2, 0, 4, new BattleFacts("enc.golem", ["boss.golem"], ["rogue"]));
        await ProcessAsync(worker, b2, 1);
        await ProcessAsync(worker, b2, 2);
        await ProcessAsync(worker, b2, 3);

        var dump = await DumpAsync(worker, labels);
        if (Environment.GetEnvironmentVariable("RPG_UPDATE_GOLDENS") == "1")
        {
            await File.WriteAllTextAsync(GoldenPath, dump.ReplaceLineEndings("\n"), Ct);
        }

        Assert.Equal((await File.ReadAllTextAsync(GoldenPath, Ct)).ReplaceLineEndings("\n"), dump.ReplaceLineEndings("\n"));
    }

    private void Battle(SeededRun run, int floor, int seq, BattleFacts facts, BattleOutcome outcome = BattleOutcome.Victory) =>
        _battles[$"{run.RunId:D}/f{floor}/c{seq}"] = (facts, outcome);

    /// <summary>An honest verifier whose battles report what the set says.</summary>
    private StepRun Replay(WorkerHarness worker, StepRequest request)
    {
        var honest = worker.StepRunner.Honest(request);
        if (request.Kind == StepKind.Genesis || honest.Verdict is not { } verdict)
        {
            return honest;
        }

        return FakeStepRunner.Ok(verdict with
        {
            Battles = [.. verdict.Battles.Select(b => _battles.TryGetValue(b.BattleId, out var said)
                ? b with { Facts = said.Facts, Outcome = said.Outcome }
                : b)],
        });
    }

    private static async Task ProcessAsync(WorkerHarness worker, SeededRun run, int stepNo)
    {
        await worker.Steps.ProcessAsync(StepJobOf(run, stepNo), Ct);
        await worker.DrainPayoutsAsync(Ct);
    }

    private static async Task<SeededRun> VerifiedStartAsync(WorkerHarness worker, Guid player, string status = "Active")
    {
        var run = await worker.SeedRunAsync(status, 0, player);
        await worker.UploadAsync(run, 1, RunActionTypes.StartRun, snapshot: true, hash: FakeStepRunner.GenesisHash);
        await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct);
        Assert.Equal(1, (await worker.RunStateAsync(run)).VerifiedSeq);
        return run;
    }

    private static (string, int, int) Short((string Status, int Epoch, int VerifiedSeq, int LastSeq) state) =>
        (state.Status, state.Epoch, state.VerifiedSeq);

    /// <summary>The money tables (Economy's database), ids and times out, every run and player id replaced by its label, rows sorted.</summary>
    private static async Task<string> DumpAsync(WorkerHarness worker, Dictionary<Guid, string> labels)
    {
        string Label(string text) => labels.Aggregate(text, (t, l) => t.Replace(l.Key.ToString("D"), l.Value, StringComparison.Ordinal));

        async Task<List<string>> Rows(string sql) => [.. (await worker.Economy.StringsAsync(sql)).Select(Label).Order(StringComparer.Ordinal)];

        var dump = new SortedDictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["wallets"] = await Rows("SELECT player_id || '|' || gems || '|' || dust FROM wallets"),
            ["completion_marks"] = await Rows(
                "SELECT player_id || '|' || character_id || '|' || challenge_id || '|' || cycle_key || '|' || battle_id FROM completion_marks"),
            ["wallet_ledger_paid"] = await Rows(
                """
                SELECT concat_ws('|', player_id, currency, delta, reason, ref_battle_id, idempotency_key, challenge_id, rule_version,
                  cycle_key, character_id)
                FROM wallet_ledger WHERE status = 'released'
                """),
        };
        return JsonSerializer.Serialize(dump, new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }
}
