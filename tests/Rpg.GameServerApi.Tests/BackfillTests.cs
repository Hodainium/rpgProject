using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Ops;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Verification;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec game-analytics G12, 3.2a, F15, 6.2 "Backfill": the one-time, throttled backfill writes the facts of the history before
/// the cutover, with the live ids, so it converges with the live path; it sends only runs started and actions received
/// before the cutover plus its margin; it waits while the outbox is behind; a rerun writes nothing; ops-admin only.
/// </summary>
[Collection(StackCollection.Name)]
public class BackfillTests(StackFixture stack)
{
    private static readonly RunStartRequest Start = new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"],
        Session: null);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> Settings(params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Outbox:Enabled"] = "false",
            ["Monitors:Interval"] = "01:00:00",
            ["Backfill:Enabled"] = "false",   // the tests drive StepOnceAsync
            ["Backfill:CutoverMargin"] = "00:00:00",
            ["Test:Admins:0"] = "operator",
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return settings;
    }

    /// <summary>
    /// A deployment that had runs before the fact writers shipped: its backfill is idle. A new database starts with it done
    /// (migration 0026, spec data-retention deviation 12), so these tests set it back, as on such a deployment.
    /// </summary>
    private static async Task<ApiFactory> UpgradedAsync(StackFixture stack, Dictionary<string, string?> settings)
    {
        var factory = await ApiFactory.RunsAsync(stack, settings: settings);
        await factory.Services.GetRequiredService<Rpg.GameServerApi.Migrations.MigrationRunner>().EnsureMigratedAsync(Ct);
        await ExecuteAsync(factory, "UPDATE fact_backfill SET state = 'idle', finished_at = NULL WHERE id = 1");
        return factory;
    }

    private static FactBackfill Job(ApiFactory factory) => factory.Services.GetRequiredService<FactBackfill>();

    private static HttpClient Http(ApiFactory factory, string player)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", Token(factory, player));
        return http;
    }

    private static async Task ExecuteAsync(ApiFactory factory, string sql)
    {
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<List<string>> TextsAsync(ApiFactory factory, string sql)
    {
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetValue(0).ToString()!);
        }

        return rows;
    }

    /// <summary>Every fact envelope in the outbox (a row's array flattened), in insert order.</summary>
    private static async Task<List<JsonElement>> FactsAsync(ApiFactory factory)
    {
        var facts = new List<JsonElement>();
        foreach (var row in await TextsAsync(factory, "SELECT payload::text FROM outbox WHERE topic <> 'verify.steps' ORDER BY seq"))
        {
            var element = JsonDocument.Parse(row).RootElement.Clone();
            facts.AddRange(element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [element]);
        }

        return facts;
    }

    /// <summary>What a consumer would see: each message's type and id, sorted (the outbox rows' ids do not reach Kafka).</summary>
    private static async Task<List<string>> MessagesAsync(ApiFactory factory) =>
        (await FactsAsync(factory)).Select(f => $"{f.GetProperty("type").GetString()}|{f.GetProperty("eventId").GetString()}")
        .Order(StringComparer.Ordinal).ToList();

    private static Task ForgetFactsAsync(ApiFactory factory) =>
        ExecuteAsync(factory, "DELETE FROM outbox WHERE topic <> 'verify.steps'");

    /// <summary>
    /// The cutover is now (margin 0): the test's runs and actions come before it, and it has passed, so the job may run. A
    /// cutover a test set an hour back stays.
    /// </summary>
    private static Task CutoverPassedAsync(ApiFactory factory) =>
        ExecuteAsync(factory, "UPDATE fact_cutover SET enabled_at = now() WHERE enabled_at > now() - interval '30 minutes'");

    /// <summary>Spec data-retention DR4: <c>?force=true</c> is refused with 400 and the finished job stays done.</summary>
    private static async Task AForcedRerunIsRefusedAsync(ApiFactory factory)
    {
        using var http = Http(factory, "operator");
        using var forced = await http.PostAsync(BackfillEndpoints.Route + "?force=true", null, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, forced.StatusCode);
        Assert.Equal(FactBackfill.StepResult.NotRunning, await Job(factory).StepOnceAsync(Ct));
        Assert.Equal(BackfillStates.Done,
            (await http.GetFromJsonAsync<BackfillStatus>(BackfillEndpoints.Route, RpgJson.Options, Ct))!.State);
    }

    private static async Task<BackfillStatus> RunToTheEndAsync(ApiFactory factory)
    {
        await CutoverPassedAsync(factory);
        using var http = Http(factory, "operator");
        using (var started = await http.PostAsync(BackfillEndpoints.Route, null, Ct))
        {
            Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
            Assert.Equal(BackfillStates.Running, (await started.Content.ReadFromJsonAsync<BackfillStatus>(RpgJson.Options, Ct))!.State);
        }

        for (var step = 0; step < 50; step++)
        {
            if (await Job(factory).StepOnceAsync(Ct) == FactBackfill.StepResult.Finished)
            {
                return (await http.GetFromJsonAsync<BackfillStatus>(BackfillEndpoints.Route, RpgJson.Options, Ct))!;
            }
        }

        throw new InvalidOperationException("the backfill did not finish");
    }

    [Fact]
    public async Task TheBackfill_NeedsTheOpsAdminRole_AndStartsIdle()
    {
        await using var factory = await UpgradedAsync(stack, Settings());
        using var player = Http(factory, "alice");
        using (var post = await player.PostAsync(BackfillEndpoints.Route, null, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        }

        using (var get = await player.GetAsync(BackfillEndpoints.Route, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, get.StatusCode);
        }

        var status = await Http(factory, "operator").GetFromJsonAsync<BackfillStatus>(BackfillEndpoints.Route, RpgJson.Options, Ct);
        Assert.Equal((BackfillStates.Idle, 0L, (Guid?)null), (status!.State, status.RunsDone, status.LastRunId));
        Assert.Equal(FactBackfill.StepResult.NotRunning, await Job(factory).StepOnceAsync(Ct));
    }

    /// <summary>
    /// F15: the backfill over runs the live path told gives exactly the live messages (same ids, so they count once), with each
    /// action's epoch derived as the live path stamped it; a rerun writes nothing.
    /// </summary>
    [Fact]
    public async Task TheBackfill_WritesTheLivePathsMessages_WithTheSameIdsAndEpochs_AndARerunWritesNothing()
    {
        await using var factory = await UpgradedAsync(stack, Settings());
        var alice = await ClientAsync(factory, "alice");
        var first = await alice.StartFencedRunAsync(Start, Ct);
        await alice.SendActionsAsync(first.RunId, RunLog.Batch(RunLog.Start(), RunLog.Battle(first.RunId, 2)), Ct);
        // A rollback to seq 2 (as the verifier's): the run's epoch is 1 from here; the next uploads carry it.
        await ExecuteAsync(factory,
            $"""
             UPDATE runs SET epoch = 1, rollbacks = 1 WHERE run_id = '{first.RunId}';
             INSERT INTO run_rollbacks (run_id, epoch, rollback_to_seq, rejected_step_no, reason, voided_actions, voided_battles, terminal, mismatch_seq)
             VALUES ('{first.RunId}', 1, 2, 2, 'StateHashMismatch', 0, 0, false, 3);
             """);
        await alice.SendActionsAsync(first.RunId, new RunActionBatch([RunLog.Room(3), RunLog.Room(4)], Epoch: 1), Ct);
        await alice.StartFencedRunAsync(Start, Ct);   // abandons the first run
        var bob = await ClientAsync(factory, "bob");
        var lost = await bob.StartFencedRunAsync(Start, Ct);
        await bob.SendActionsAsync(lost.RunId, RunLog.Batch(RunLog.Start()), Ct);
        await bob.EndRunAsync(lost.RunId, RunLog.End(2, RunEndStatus.Lost), Ct);

        var live = await MessagesAsync(factory);
        Assert.Contains($"{FactTypes.RunEnded}|{FactIds.Ended(Guid.Parse(first.RunId), "Abandoned")}", live);
        await ForgetFactsAsync(factory);   // as if the facts had never been written: the history before the cutover

        var status = await RunToTheEndAsync(factory);
        var backfilled = await MessagesAsync(factory);
        // The live path never wrote the faked rollback's fact; the backfill reads it from run_rollbacks.
        Assert.Equal(live.Append($"{FactTypes.RunRolledBack}|{FactIds.Rollback(Guid.Parse(first.RunId), 1)}")
            .Order(StringComparer.Ordinal), backfilled);
        Assert.Equal(
            ["1|0", "2|0", "3|1", "4|1"],
            (await FactsAsync(factory)).Where(f => f.GetProperty("type").GetString() == FactTypes.RunActionAccepted
                                                && f.GetProperty("runId").GetString() == first.RunId)
            .Select(f => $"{f.GetProperty("payload").GetProperty("seq")}|{f.GetProperty("payload").GetProperty("epoch")}"));
        var rows = long.Parse((await TextsAsync(factory, "SELECT count(*) FROM outbox WHERE topic <> 'verify.steps'"))[0]);
        Assert.Equal((BackfillStates.Done, 3L, rows, false), (status.State, status.RunsDone, status.RowsWritten, status.Paused));
        Assert.NotNull(status.FinishedAt);

        // A POST on a finished job answers 409 with its status and starts nothing.
        using (var finished = await Http(factory, "operator").PostAsync(BackfillEndpoints.Route, null, Ct))
        {
            Assert.Equal(HttpStatusCode.Conflict, finished.StatusCode);
            Assert.Equal(BackfillStates.Done, (await finished.Content.ReadFromJsonAsync<BackfillStatus>(RpgJson.Options, Ct))!.State);
        }

        Assert.Equal(FactBackfill.StepResult.NotRunning, await Job(factory).StepOnceAsync(Ct));

        // Spec data-retention DR4: a forced rerun is refused (it would send every fact again), and nothing starts.
        await AForcedRerunIsRefusedAsync(factory);
        Assert.Equal(backfilled, await MessagesAsync(factory));

        // Over the live rows the run-level facts are skipped (same ids); the actions go out in rows of the backfill's own ids,
        // and the consumer drops their messages by id (F1).
        Assert.Equal(backfilled.Count, (await MessagesAsync(factory)).Distinct().Count());
    }

    /// <summary>G12, 3.2a: runs started after the cutover plus its margin are not sent; in older runs, actions received after it are not.</summary>
    [Fact]
    public async Task TheBackfill_SendsOnlyRunsAndActionsFromBeforeTheCutover()
    {
        await using var factory = await UpgradedAsync(stack, Settings(("Backfill:CutoverMargin", "00:00:00")));
        var alice = await ClientAsync(factory, "alice");
        var old = await alice.StartFencedRunAsync(Start, Ct);
        await alice.SendActionsAsync(old.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.Room(3), RunLog.Room(4)), Ct);
        var bob = await ClientAsync(factory, "bob");
        var late = await bob.StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory,
            $"""
             UPDATE fact_cutover SET enabled_at = now() - interval '1 hour';
             UPDATE runs SET started_at = now() - interval '2 hours' WHERE run_id = '{old.RunId}';
             UPDATE run_actions SET received_at = now() - interval '90 minutes' WHERE run_id = '{old.RunId}' AND seq <= 2;
             """);
        await ForgetFactsAsync(factory);

        var status = await RunToTheEndAsync(factory);

        var facts = await FactsAsync(factory);
        Assert.DoesNotContain(facts, f => f.GetProperty("runId").GetString() == late.RunId);
        Assert.Equal([1, 2], facts.Where(f => f.GetProperty("type").GetString() == FactTypes.RunActionAccepted)
            .Select(f => f.GetProperty("payload").GetProperty("seq").GetInt32()));
        Assert.Contains(facts, f => f.GetProperty("type").GetString() == FactTypes.RunStarted);
        Assert.Equal(1, status.RunsDone);
        Assert.Equal(DateTimeOffset.UtcNow.AddHours(-1), status.Cutoff, TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// Spec economy-split E19 (user 2026-12-07): the analytics backfill writes a Rejected run's history with its RunRejected
    /// (reason Replay, RejectedAt its ended_at); a forced rerun is refused and writes nothing (spec data-retention DR4).
    /// </summary>
    [Fact]
    public async Task TheBackfill_WritesARejectedRunsRunRejected()
    {
        await using var factory = await UpgradedAsync(stack, Settings());
        var old = await (await ClientAsync(factory, "alice")).StartFencedRunAsync(Start, Ct);
        var endedAt = new DateTimeOffset(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);
        await ExecuteAsync(factory,
            $"""
             UPDATE fact_cutover SET enabled_at = now() - interval '1 hour';
             UPDATE runs SET started_at = now() - interval '2 hours', status = 'Rejected', ended_at = '{endedAt:O}',
               rollback_reason = 'StateMismatch', final_fact = 'rejected' WHERE run_id = '{old.RunId}';
             """);
        await ForgetFactsAsync(factory);

        await RunToTheEndAsync(factory);

        var facts = await FactsAsync(factory);
        var rejected = facts.Single(f => f.GetProperty("type").GetString() == FactTypes.RunRejected).GetProperty("payload");
        Assert.Equal(RunRejectedReasons.Replay, rejected.GetProperty("reason").GetString());
        Assert.Equal(endedAt, rejected.GetProperty("rejectedAt").GetDateTimeOffset());
        Assert.Contains(facts, f => f.GetProperty("type").GetString() == FactTypes.RunStarted);

        var before = facts.Count;
        await AForcedRerunIsRefusedAsync(factory);
        Assert.Equal(before, (await FactsAsync(factory)).Count);
    }

    /// <summary>
    /// Spec economy-split E19 (user 2026-12-07): no deploy step. At startup the API writes RunRejected for every Rejected run
    /// (0021 set their final_fact, the fact was missing) through the normal writer: reason Operator when rollback_reason says
    /// so, else Replay; RejectedAt the run's ended_at; never for another status. Once done it stays done; rerun from the
    /// start it writes nothing new (fact ids).
    /// </summary>
    [Fact]
    public async Task AtStartup_EveryRejectedRun_GetsItsRunRejected_Once()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Settings());
        var replay = await (await ClientAsync(factory, "alice")).StartFencedRunAsync(Start, Ct);
        var byOperator = await (await ClientAsync(factory, "bob")).StartFencedRunAsync(Start, Ct);
        var lost = await (await ClientAsync(factory, "carol")).StartFencedRunAsync(Start, Ct);
        var endedAt = new DateTimeOffset(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);
        await ExecuteAsync(factory,
            $"""
             UPDATE runs SET status = 'Rejected', ended_at = '{endedAt:O}', rollback_reason = 'StateMismatch', final_fact = 'rejected'
               WHERE run_id = '{replay.RunId}';
             UPDATE runs SET status = 'Rejected', ended_at = '{endedAt:O}', rollback_reason = 'Operator', final_fact = 'rejected'
               WHERE run_id = '{byOperator.RunId}';
             UPDATE runs SET status = 'Lost', ended_at = now() WHERE run_id = '{lost.RunId}';
             """);
        await ForgetFactsAsync(factory);
        var job = factory.Services.GetRequiredService<FinalFactBackfill>();

        async Task RunFromTheStartAsync()
        {
            await ExecuteAsync(factory, "UPDATE final_fact_backfill SET done_at = NULL, last_run_id = NULL WHERE id = 1");
            for (var step = 0; step < 20; step++)
            {
                if (await job.StepOnceAsync(Ct) == FinalFactBackfill.StepResult.Done)
                {
                    return;
                }
            }

            throw new InvalidOperationException("the final-fact backfill did not finish");
        }

        await RunFromTheStartAsync();

        var facts = await FactsAsync(factory);
        Assert.Equal([FactTypes.RunRejected, FactTypes.RunRejected], facts.Select(f => f.GetProperty("type").GetString()));
        foreach (var (run, reason) in new[] { (replay.RunId, RunRejectedReasons.Replay), (byOperator.RunId, RunRejectedReasons.Operator) })
        {
            var rejected = facts.Single(f => f.GetProperty("runId").GetString() == run).GetProperty("payload");
            Assert.Equal(reason, rejected.GetProperty("reason").GetString());
            Assert.Equal(endedAt, rejected.GetProperty("rejectedAt").GetDateTimeOffset());
        }

        Assert.Equal(FinalFactBackfill.StepResult.Done, await job.StepOnceAsync(Ct));   // done stays done
        await RunFromTheStartAsync();
        Assert.Equal(2, (await FactsAsync(factory)).Count);
    }

    /// <summary>
    /// G22, 3.2a: a verified run's verified facts (floors, the prefix, the verified actions, RunVerified dated by its last
    /// verified step).
    /// </summary>
    [Fact]
    public async Task AVerifiedRun_GetsItsVerifiedFacts()
    {
        await using var factory = await UpgradedAsync(stack, Settings());
        var alice = await ClientAsync(factory, "alice");
        var run = await alice.StartFencedRunAsync(Start, Ct);
        await alice.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Battle(run.RunId, 2), RunLog.Room(3)), Ct);
        var stepVerifiedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        await ExecuteAsync(factory,
            $"""
             UPDATE runs SET status = 'Won', verified_seq = 3, ended_at = now()
               WHERE run_id = '{run.RunId}';
             UPDATE run_steps SET status = 'Verified', verdict = '{"{}"}', verified_at = '{stepVerifiedAt:O}' WHERE run_id = '{run.RunId}';
             UPDATE run_floors SET end_seq = 3, verified_at = now(), digest = '{"{\"rooms\":[]}"}' WHERE run_id = '{run.RunId}' AND floor = 0;
             """);
        await ForgetFactsAsync(factory);

        await RunToTheEndAsync(factory);

        var facts = await FactsAsync(factory);
        var types = facts.Select(f => f.GetProperty("type").GetString()).ToList();
        Assert.Contains(FactTypes.RunEnded, types);
        Assert.Equal(3, types.Count(t => t == FactTypes.RunActionAccepted));

        Assert.Equal(1, types.Count(t => t == FactTypes.FloorVerified));
        Assert.Equal(3, facts.Single(f => f.GetProperty("type").GetString() == FactTypes.PrefixAdvanced)
            .GetProperty("payload").GetProperty("verifiedSeq").GetInt32());
        Assert.Equal([1, 2, 3], facts.Where(f => f.GetProperty("type").GetString() == FactTypes.ActionVerified)
            .Select(f => f.GetProperty("payload").GetProperty("seq").GetInt32()));
        var verified = facts.Single(f => f.GetProperty("type").GetString() == FactTypes.RunVerified).GetProperty("payload");
        Assert.Equal(stepVerifiedAt, verified.GetProperty("verifiedAt").GetDateTimeOffset());
        Assert.Equal("Won", verified.GetProperty("status").GetString());
        Assert.True(verified.GetProperty("partyMoves").GetInt64() > 0);   // the battle's action-log entries
        // In the order the live path writes them: the run before its actions, the verified stream last.
        Assert.Equal(FactTypes.RunStarted, types[0]);
        Assert.Equal(FactTypes.RunVerified, types[^1]);
    }

    /// <summary>G12: before each batch the job waits while the outbox is behind (an old unpublished row, or too many).</summary>
    [Theory]
    [InlineData("age")]
    [InlineData("count")]
    public async Task TheBackfill_WaitsWhileTheOutboxIsBehind(string why)
    {
        await using var factory = await UpgradedAsync(stack, why == "age"
            ? Settings(("Backfill:MaxOutboxAge", "00:00:05"))
            : Settings(("Backfill:MaxUnpublished", "1")));
        var alice = await ClientAsync(factory, "alice");
        await alice.StartFencedRunAsync(Start, Ct);   // the genesis job and RunStarted: two unpublished rows
        if (why == "age")
        {
            await ExecuteAsync(factory, "UPDATE outbox SET created_at = now() - interval '1 minute'");
        }

        await CutoverPassedAsync(factory);
        using var http = Http(factory, "operator");
        using (await http.PostAsync(BackfillEndpoints.Route, null, Ct))
        {
        }

        Assert.Equal(FactBackfill.StepResult.Throttled, await Job(factory).StepOnceAsync(Ct));
        Assert.True((await http.GetFromJsonAsync<BackfillStatus>(BackfillEndpoints.Route, RpgJson.Options, Ct))!.Paused);
        Assert.Equal(0L, (await http.GetFromJsonAsync<BackfillStatus>(BackfillEndpoints.Route, RpgJson.Options, Ct))!.RunsDone);

        await ExecuteAsync(factory, "DELETE FROM outbox");   // the relay caught up (deleted on confirm, spec data-retention DR4)
        Assert.Equal(FactBackfill.StepResult.Batch, await Job(factory).StepOnceAsync(Ct));
        var status = await http.GetFromJsonAsync<BackfillStatus>(BackfillEndpoints.Route, RpgJson.Options, Ct);
        Assert.Equal((1L, false), (status!.RunsDone, status.Paused));
    }

    /// <summary>
    /// G12: the margin covers old-build instances still accepting uploads without facts, so the job waits until the cutover
    /// plus its margin has passed (review fix: it could otherwise finish first and miss their actions for good).
    /// </summary>
    [Fact]
    public async Task TheBackfill_WaitsUntilTheCutoverMarginHasPassed()
    {
        await using var factory = await UpgradedAsync(stack, Settings(("Backfill:CutoverMargin", "00:10:00")));
        var alice = await ClientAsync(factory, "alice");
        await alice.StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory, "DELETE FROM outbox; UPDATE fact_cutover SET enabled_at = now()");
        using var http = Http(factory, "operator");
        using (await http.PostAsync(BackfillEndpoints.Route, null, Ct))
        {
        }

        Assert.Equal(FactBackfill.StepResult.Throttled, await Job(factory).StepOnceAsync(Ct));
        Assert.True((await http.GetFromJsonAsync<BackfillStatus>(BackfillEndpoints.Route, RpgJson.Options, Ct))!.Paused);

        await ExecuteAsync(factory,
            "UPDATE fact_cutover SET enabled_at = now() - interval '11 minutes'; UPDATE runs SET started_at = now() - interval '12 minutes'");
        Assert.Equal(FactBackfill.StepResult.Batch, await Job(factory).StepOnceAsync(Ct));
    }

    /// <summary>Two API instances never run the same batch: the job row is taken with SKIP LOCKED.</summary>
    [Fact]
    public async Task ABatch_IsSkippedWhileAnotherInstanceHoldsTheJob()
    {
        await using var factory = await UpgradedAsync(stack, Settings());
        var alice = await ClientAsync(factory, "alice");
        await alice.StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory, "DELETE FROM outbox");
        await CutoverPassedAsync(factory);
        using (await Http(factory, "operator").PostAsync(BackfillEndpoints.Route, null, Ct))
        {
        }

        await using var other = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct);
        await using var transaction = await other.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM fact_backfill WHERE id = 1 FOR UPDATE", other, transaction))
        {
            await hold.ExecuteScalarAsync(Ct);
        }

        Assert.Equal(FactBackfill.StepResult.Busy, await Job(factory).StepOnceAsync(Ct));
        await transaction.RollbackAsync(Ct);
        Assert.Equal(FactBackfill.StepResult.Batch, await Job(factory).StepOnceAsync(Ct));
    }
}
