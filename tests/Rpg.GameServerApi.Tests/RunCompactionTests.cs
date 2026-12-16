using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Facts;
using Rpg.Hosting.Retention;
using Rpg.Verification;
using StackExchange.Redis;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec data-retention DR1, DR2, 2.2, 6.2: a final run is compacted <c>Retention:RunCompactAfter</c> (7 days) after it ended: its
/// checkpoints (<c>snapshot</c>, <c>verified_snapshot</c>) are cleared and its steps deleted but the <c>Rejected</c> ones; its inputs
/// stay, and what the client reads of it (the run summary, its battles) answers the same, with Redis or without (F8). A run that is
/// not final, too young, has open work (F4) or is still the fact backfill's input is left alone. The run's age is set in the
/// database (the pass compares it with the API's clock).
/// </summary>
[Collection(StackCollection.Name)]
public class RunCompactionTests(StackFixture stack)
{
    private static readonly RunStartRequest Start =
        new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"], Session: null);

    private static readonly Dictionary<string, string?> Quiet = new()
    {
        ["Outbox:Enabled"] = "false",
        ["Monitors:Interval"] = "01:00:00",
        ["Verdicts:Enabled"] = "false",
        // The test database's cutover is its creation: with no margin, a run started after it is not the fact backfill's input.
        ["Backfill:CutoverMargin"] = "00:00:00",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Rule = RunRetention.CompactionRule;

    /// <summary>DR2, 6.2: checkpoints cleared, steps gone, inputs kept, the client's reads unchanged (golden JSON), even after a flush (F8).</summary>
    [Fact]
    public async Task AFinalRun_AWeekAfterItsEnd_IsCompacted_AndReadsTheSame()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var runId = await FinalRunAsync(factory, "alice", TimeSpan.FromDays(8));
        var inputs = await InputsAsync(factory, runId);
        var summaryBefore = Json(await client.GetRunAsync(runId, Ct));
        var battleBefore = Json(await client.GetBattleAsync(runId, 2, Ct));
        Assert.True(await ScalarAsync(factory, $"SELECT count(*) FROM run_actions WHERE run_id = '{runId}' AND snapshot IS NOT NULL") > 0);
        Assert.True(await ScalarAsync(factory, $"SELECT count(*) FROM run_steps WHERE run_id = '{runId}'") > 0);

        var report = await PassAsync(factory);

        Assert.Equal(1L, report.Count(Rule, RetentionResults.Compacted));
        Assert.Equal(0L, await ScalarAsync(factory,
            $"SELECT count(*) FROM run_actions WHERE run_id = '{runId}' AND (snapshot IS NOT NULL OR verified_snapshot IS NOT NULL)"));
        Assert.Equal(0L, await ScalarAsync(factory, $"SELECT count(*) FROM run_steps WHERE run_id = '{runId}'"));
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM runs WHERE run_id = '{runId}' AND compacted_at IS NOT NULL"));
        Assert.Equal(inputs, await InputsAsync(factory, runId));   // DR1: the record is untouched
        Assert.Equal(summaryBefore, Json(await client.GetRunAsync(runId, Ct)));
        Assert.Equal(battleBefore, Json(await client.GetBattleAsync(runId, 2, Ct)));

        await FlushAsync(runId, 2);   // F8 (acceptance 4): the caches go, Postgres answers
        Assert.Equal(summaryBefore, Json(await client.GetRunAsync(runId, Ct)));
        Assert.Equal(battleBefore, Json(await client.GetBattleAsync(runId, 2, Ct)));

        var again = await PassAsync(factory);   // F2: idempotent; nothing left to do
        Assert.Equal(0L, again.Count(Rule, RetentionResults.Compacted));
        Assert.Equal(0L, RetentionMetrics.LastBacklog(RunRetention.Service, Rule));
    }

    /// <summary>F9 (acceptance 5): a rejected step's 2002 verdict and the rollback row stay after compaction.</summary>
    [Fact]
    public async Task ARejectedStep_AndTheRollback_StayAfterCompaction()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var runId = await FinalRunAsync(factory, "alice", TimeSpan.FromDays(8));
        await ExecuteAsync(factory,
            $$"""
              INSERT INTO run_steps (run_id, epoch, step_no, from_seq, to_seq, kind, status, verdict)
              VALUES ('{{runId}}', 0, 90, 3, 4, 'segment', 'Rejected', '{"status":"Rejected","errorCode":2002}');
              INSERT INTO run_rollbacks (run_id, epoch, rollback_to_seq, rejected_step_no, reason, voided_actions, voided_battles,
                terminal, mismatch_seq)
              VALUES ('{{runId}}', 0, 3, 90, 'StateHashMismatch', 1, 0, false, 4);
              """);

        await PassAsync(factory);

        Assert.Equal(["Rejected:2002"], await ListAsync(factory,
            $"SELECT status || ':' || (verdict ->> 'errorCode') FROM run_steps WHERE run_id = '{runId}'"));
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM run_rollbacks WHERE run_id = '{runId}'"));
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM runs WHERE run_id = '{runId}' AND compacted_at IS NOT NULL"));
    }

    /// <summary>
    /// F4: only final runs past the window, with no Pending step (waiting or dead-lettered and undecided) and no parked verdict.
    /// The ones with open work are counted <c>busy</c> and stay on the backlog; the rest are untouched and not counted.
    /// </summary>
    [Fact]
    public async Task OpenWork_NotFinal_OrTooYoung_IsNeverTouched()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var pending = await FinalRunAsync(factory, "pending", TimeSpan.FromDays(8));
        var deadLettered = await FinalRunAsync(factory, "dead", TimeSpan.FromDays(8));
        var parked = await FinalRunAsync(factory, "parked", TimeSpan.FromDays(8));
        var young = await FinalRunAsync(factory, "young", TimeSpan.FromDays(6));
        var notFinal = await FinalRunAsync(factory, "open", TimeSpan.FromDays(8));
        var done = await FinalRunAsync(factory, "done", TimeSpan.FromDays(8));
        await ExecuteAsync(factory,
            $"""
             UPDATE run_steps SET status = 'Pending', verdict = NULL WHERE run_id = '{pending}' AND step_no = 1;
             UPDATE run_steps SET status = 'Pending', verdict = NULL, dead_lettered_at = now(), dead_letter_reason = 'attempts'
               WHERE run_id = '{deadLettered}' AND step_no = 1;
             INSERT INTO parked_verdicts (event_id, topic, partition, "offset", key, value, headers, reason, attempts)
               VALUES (gen_random_uuid(), 'verify.verdicts', 0, 1, '{parked}', '\x00', '{"{}"}', 'unreadable', 1);
             UPDATE runs SET final_fact = NULL WHERE run_id = '{notFinal}';
             """);

        var report = await PassAsync(factory);

        Assert.Equal(1L, report.Count(Rule, RetentionResults.Compacted));
        Assert.Equal(3L, report.Count(Rule, RetentionResults.Busy));
        Assert.Equal([done], await ListAsync(factory, "SELECT run_id::text FROM runs WHERE compacted_at IS NOT NULL"));
        foreach (var kept in new[] { pending, deadLettered, parked, young, notFinal })
        {
            Assert.True(await ScalarAsync(factory, $"SELECT count(*) FROM run_actions WHERE run_id = '{kept}' AND snapshot IS NOT NULL") > 0, kept);
        }

        Assert.Equal(3L, RetentionMetrics.LastBacklog(RunRetention.Service, Rule));   // the busy ones wait, visible
    }

    /// <summary>
    /// DR2 (review fix): the window counts from when the run became final (<c>final_at</c>), not from its end: a run closed by the
    /// operator long after it ended keeps its 7 days for a look at the incident. A run final before 0025 (no <c>final_at</c>)
    /// counts from its end.
    /// </summary>
    [Fact]
    public async Task TheWindow_CountsFromTheFinalFact_NotFromTheEnd()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var lateFinal = await FinalRunAsync(factory, "late", TimeSpan.FromDays(9));
        var older = await FinalRunAsync(factory, "older", TimeSpan.FromDays(9));
        await ExecuteAsync(factory,
            $"""
             UPDATE runs SET final_at = now() - interval '1 day' WHERE run_id = '{lateFinal}';
             UPDATE runs SET final_at = NULL WHERE run_id = '{older}';
             """);

        var report = await PassAsync(factory);

        Assert.Equal(1L, report.Count(Rule, RetentionResults.Compacted));
        Assert.Equal([older], await ListAsync(factory, "SELECT run_id::text FROM runs WHERE compacted_at IS NOT NULL"));
    }

    /// <summary>The final fact's claim stamps <c>final_at</c> once; a repeated claim leaves it.</summary>
    [Fact]
    public async Task TheFinalClaim_StampsFinalAt()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var runId = await FinalRunAsync(factory, "alice", TimeSpan.Zero);
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM runs WHERE run_id = '{runId}' AND final_at IS NOT NULL AND final_at > now() - interval '1 minute'"));
    }

    /// <summary>
    /// Spec 2 ("the game never sees a purge", review): a client retry of an upload or an end it already made (its acknowledgement
    /// lost, the client offline past the window) gets the same answer after the compaction as before it, although the snapshots
    /// it is compared with are gone.
    /// </summary>
    [Fact]
    public async Task ARetriedUploadOrEnd_AnswersTheSame_AfterCompaction()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var runId = await FinalRunAsync(factory, "alice", TimeSpan.FromDays(8));
        var batch = RunLog.Batch(RunLog.Start(), RunLog.Battle(runId, 2), RunLog.Room(3));
        var end = RunLog.End(4, RunEndStatus.Lost);
        var uploadBefore = Json(await client.SendActionsAsync(runId, batch, Ct));
        var endBefore = Json(await client.EndRunAsync(runId, end, Ct));

        Assert.Equal(1L, (await PassAsync(factory)).Count(Rule, RetentionResults.Compacted));

        Assert.Equal(uploadBefore, Json(await client.SendActionsAsync(runId, batch, Ct)));
        Assert.Equal(endBefore, Json(await client.EndRunAsync(runId, end, Ct)));
        Assert.Equal(0L, await ScalarAsync(factory,
            $"SELECT count(*) FROM run_actions WHERE run_id = '{runId}' AND (snapshot IS NOT NULL OR verified_snapshot IS NOT NULL)"));
    }

    /// <summary>
    /// Review (VerifyJobsForUnknownSteps): a late job for a step compaction deleted is answered "no longer needed" (409 run_gone),
    /// not 404 unknown_step, which stays a bug signal; a step of a run that was never compacted is still unknown.
    /// </summary>
    [Fact]
    public async Task ALateJobForACompactedStep_IsRunGone_NotAnUnknownStep()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var runId = Guid.Parse(await FinalRunAsync(factory, "alice", TimeSpan.FromDays(8)));
        await PassAsync(factory);
        var inputs = factory.Services.GetRequiredService<Rpg.GameServerApi.Runs.Steps.StepInputs>();

        var late = await inputs.GetAsync(runId, 0, 1, Ct);
        var unknown = await inputs.GetAsync(Guid.NewGuid(), 0, 1, Ct);

        var gone = Assert.IsType<Rpg.GameServerApi.Runs.Steps.StepInputOutcome.Gone>(late);
        Assert.Equal(Rpg.Contracts.Internal.StepInputReasons.RunGone, gone.Conflict.Reason);
        Assert.IsType<Rpg.GameServerApi.Runs.Steps.StepInputOutcome.NotFound>(unknown);
    }

    /// <summary>Review (batch size): compaction takes <c>Retention:RunCompactBatchRuns</c> runs per transaction and goes on until done.</summary>
    [Fact]
    public async Task Compaction_TakesItsOwnBatchSize_AndFinishesInOnePass()
    {
        await using var factory = await ApiFactory.RunsAsync(stack,
            settings: new Dictionary<string, string?>(Quiet) { ["Retention:RunCompactBatchRuns"] = "1", ["Retention:BatchPause"] = "00:00:00" });
        foreach (var player in new[] { "a", "b", "c" })
        {
            await FinalRunAsync(factory, player, TimeSpan.FromDays(8));
        }

        var report = await PassAsync(factory);

        Assert.Equal(3L, report.Count(Rule, RetentionResults.Compacted));
        Assert.Equal(3L, await ScalarAsync(factory, "SELECT count(*) FROM runs WHERE compacted_at IS NOT NULL"));
    }

    /// <summary>F4: a run another transaction holds (the aggregator, an upload) is skipped, then compacted on the next pass.</summary>
    [Fact]
    public async Task ARunHeldByALiveTransaction_IsLeftForTheNextPass()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var runId = await FinalRunAsync(factory, "alice", TimeSpan.FromDays(8));
        await using (var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await using var hold = new NpgsqlCommand($"SELECT 1 FROM runs WHERE run_id = '{runId}' FOR UPDATE", connection, transaction);
            await hold.ExecuteNonQueryAsync(Ct);

            var held = await PassAsync(factory);

            Assert.Equal(0L, held.Count(Rule, RetentionResults.Compacted));
        }

        var free = await PassAsync(factory);
        Assert.Equal(1L, free.Count(Rule, RetentionResults.Compacted));
    }

    /// <summary>
    /// Added in PR 2: until the one-time fact backfill (game-analytics G12) is done, a run started before its cutover is its input
    /// (it reads the run's step verdicts) and is not compacted, but counts on the backlog; once it is done, the run is compacted.
    /// </summary>
    [Fact]
    public async Task ARunTheFactBackfillStillReads_WaitsUntilItIsDone()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var runId = await FinalRunAsync(factory, "alice", TimeSpan.FromDays(8));
        await ExecuteAsync(factory, "UPDATE fact_cutover SET enabled_at = now() + interval '1 hour'");   // the run predates it

        var waiting = await PassAsync(factory);
        Assert.Equal(1L, RetentionMetrics.LastBacklog(RunRetention.Service, Rule));   // held, but visible on the backlog
        await ExecuteAsync(factory, "UPDATE fact_backfill SET state = 'done', finished_at = now()");
        var done = await PassAsync(factory);

        Assert.Equal(0L, waiting.Count(Rule, RetentionResults.Compacted));
        Assert.Equal(1L, done.Count(Rule, RetentionResults.Compacted));
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM runs WHERE run_id = '{runId}' AND compacted_at IS NOT NULL"));
    }

    /// <summary>DR13: under dry run nothing changes; the pass counts what it would compact.</summary>
    [Fact]
    public async Task DryRun_CountsTheRun_AndChangesNothing()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?>(Quiet) { ["Retention:DryRun"] = "true" });
        var runId = await FinalRunAsync(factory, "alice", TimeSpan.FromDays(8));

        var report = await PassAsync(factory);

        Assert.Equal(1L, report.Count(Rule, RetentionResults.WouldDelete));
        Assert.Equal(0L, await ScalarAsync(factory, $"SELECT count(*) FROM runs WHERE run_id = '{runId}' AND compacted_at IS NOT NULL"));
        Assert.True(await ScalarAsync(factory, $"SELECT count(*) FROM run_steps WHERE run_id = '{runId}'") > 0);
    }

    /// <summary>3.3: <c>RunCompactAfter</c> under a day, or a compaction batch under one run, refuses to start.</summary>
    [Fact]
    public void RunCompactAfter_UnderADay_IsInvalid()
    {
        Assert.False(RunRetentionOptions.Valid(new RunRetentionOptions { RunCompactAfter = TimeSpan.FromHours(23) }));
        Assert.False(RunRetentionOptions.Valid(new RunRetentionOptions { RunCompactBatchRuns = 0 }));
        Assert.True(RunRetentionOptions.Valid(new RunRetentionOptions()));
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    internal static Task<RetentionPassReport> PassAsync(ApiFactory factory) =>
        factory.Services.GetRequiredService<RetentionHost>().RunPassAsync(Ct);

    /// <summary>
    /// A run played through the endpoints (start, a battle at seq 2, a room, a death at seq 4), every step and the battle verified
    /// (SQL standing in for the verifier, with its snapshots), its final fact claimed as the aggregator does, ended and final
    /// <paramref name="endedAgo"/> ago.
    /// </summary>
    internal static async Task<string> FinalRunAsync(ApiFactory factory, string player, TimeSpan endedAgo)
    {
        var client = await ClientAsync(factory, player);
        var run = await client.StartFencedRunAsync(Start, Ct);
        var id = run.RunId;
        await client.SendActionsAsync(id, RunLog.Batch(RunLog.Start(), RunLog.Battle(id, 2), RunLog.Room(3)), Ct);
        await client.EndRunAsync(id, RunLog.End(4, RunEndStatus.Lost), Ct);
        var verdict = JsonSerializer.Serialize(new BattleVerdict(ReplayVerdict.Verified, null, null, null, BattleOutcome.Victory, 3,
            new string('b', 64), ApiFactory.TestRuleset, "test", DateTimeOffset.UtcNow), RpgJson.Options);
        await ExecuteAsync(factory,
            $$"""
              UPDATE run_steps SET status = 'Verified', verdict = '{"status":"Verified"}', verified_at = now() WHERE run_id = '{{id}}';
              UPDATE battle_sessions SET status = 'Verified', verdict = '{{verdict}}', verified_at = now() WHERE run_id = '{{id}}';
              UPDATE run_actions SET verified_snapshot = snapshot WHERE run_id = '{{id}}' AND snapshot IS NOT NULL;
              UPDATE runs SET verified_seq = last_seq WHERE run_id = '{{id}}';
              """);
        await using (var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct))
        {
            using var tally = FactTally.Begin();
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            Assert.True(await RunFacts.RunVerifiedIfCompleteAsync(connection, transaction, Guid.Parse(id), DateTimeOffset.UtcNow, Ct));
            await transaction.CommitAsync(Ct);
            tally.Commit();
        }

        if (endedAgo == TimeSpan.Zero)
        {
            return id;   // as the claim stamped it
        }

        await ExecuteAsync(factory,
            $"UPDATE runs SET ended_at = now() - make_interval(secs => {endedAgo.TotalSeconds}), final_at = now() - make_interval(secs => {endedAgo.TotalSeconds}) WHERE run_id = '{id}'");
        return id;
    }

    /// <summary>The run's record (DR1): its row but <c>compacted_at</c>, floors, actions without the checkpoints, battles, rollbacks.</summary>
    private static async Task<List<string>> InputsAsync(ApiFactory factory, string runId) =>
    [
        .. await ListAsync(factory, $"SELECT (to_jsonb(r) - 'compacted_at')::text FROM runs r WHERE run_id = '{runId}'"),
        .. await ListAsync(factory, $"SELECT to_jsonb(f)::text FROM run_floors f WHERE run_id = '{runId}' ORDER BY floor"),
        .. await ListAsync(factory,
            $"SELECT (to_jsonb(a) - 'snapshot' - 'verified_snapshot')::text FROM run_actions a WHERE run_id = '{runId}' ORDER BY seq"),
        .. await ListAsync(factory, $"SELECT to_jsonb(b)::text FROM battle_sessions b WHERE run_id = '{runId}' ORDER BY run_seq"),
        .. await ListAsync(factory, $"SELECT to_jsonb(x)::text FROM run_rollbacks x WHERE run_id = '{runId}'"),
    ];

    internal static async Task<List<string>> ListAsync(ApiFactory factory, string sql)
    {
        var rows = new List<string>();
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, RpgJson.Options);

    private async Task FlushAsync(string runId, int seq)
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(stack.RedisConnectionString);
        var id = Guid.Parse(runId);
        await redis.GetDatabase().KeyDeleteAsync(
            [RunSummaryCache.SummaryKey(id), VerifyPolicy.VerdictKey(id, seq), VerifyPolicy.SessionKey(id, seq)]);
    }
}
