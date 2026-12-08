using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Migrations;
using Rpg.Hosting.Facts;
using Rpg.Verification;
using Rpg.VerifierWorker.Tests.Infrastructure;
using static Rpg.VerifierWorker.Tests.Infrastructure.WorkerHarness;

namespace Rpg.VerifierWorker.Tests;

/// <summary>
/// Spec economy-split E3 (PR 3), 6: payouts from final facts. Runs writes a battle's <c>ActionVerified</c> (with the verdict's
/// <c>Facts</c> and <c>Outcome</c>) when the verified prefix reaches it; Economy's consumer (<c>rpg-economy-runs</c>, in the Economy
/// service since PR 4b) pays it into Economy's database. F3 to F6 and F8, over the production consumer (Economy's
/// <c>RunFactsHandler</c>) and, for F4, the shared consumer host on a real broker.
/// </summary>
[Collection(StackCollection.Name)]
public class PayoutTests(Stack stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BattleFacts Lich => new("enc.boss", ["boss.lich"], ["warrior"]);

    private static BattleFacts Golem => new("enc.boss", ["boss.golem"], ["warrior"]);

    private static async Task<SeededRun> VerifiedStartAsync(WorkerHarness worker)
    {
        var run = await worker.SeedRunAsync();
        await worker.UploadAsync(run, 1, RunActionTypes.StartRun, snapshot: true, hash: FakeStepRunner.GenesisHash);
        Assert.Equal("verified", (await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct)).Result);
        return run;
    }

    /// <summary>A run with a verified start and a verified boss battle at seq 2 (step 1): its ActionVerified is in the outbox.</summary>
    private static async Task<SeededRun> RunWithAPaidBossAsync(WorkerHarness worker)
    {
        worker.StepRunner.Facts = Lich;
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true);
        Assert.Equal("verified", (await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct)).Result);
        return run;
    }

    private static async Task<long> WalletAsync(WorkerHarness worker, Guid player) =>
        await worker.Economy.ScalarAsync<int?>("SELECT gems::int FROM wallets WHERE player_id = $1", player) ?? 0;

    /// <summary>Every ActionVerified message the outbox holds, as the sink would publish them.</summary>
    private static async Task<List<FactMessage>> VerifiedMessagesAsync(WorkerHarness worker)
    {
        var messages = new List<FactMessage>();
        await using var command = worker.Data.CreateCommand("SELECT key, payload::text FROM outbox WHERE type = $1 ORDER BY seq");
        command.Parameters.Add(new NpgsqlParameter { Value = FactTypes.ActionVerified });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            messages.AddRange(PayoutMessages(reader.GetString(0), reader.GetString(1), messages.Count));
        }

        return messages;
    }

    private static string BattleId(SeededRun run, int floor, int cell) => $"{run.RunId:D}/f{floor}/c{cell}";

    // ---- what Runs writes ------------------------------------------------------------------------------------------

    /// <summary>Spec economy-split 3.1: a battle's ActionVerified carries the stored verdict's facts and outcome; others none.</summary>
    [Fact]
    public async Task ActionVerified_CarriesTheStoredVerdictsFactsAndOutcome()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await RunWithAPaidBossAsync(worker);

        var facts = new List<JsonElement>();
        foreach (var row in await worker.StringsAsync("SELECT payload::text FROM outbox WHERE type = $1 ORDER BY seq", FactTypes.ActionVerified))
        {
            var element = JsonDocument.Parse(row).RootElement.Clone();
            facts.AddRange(element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [element]);
        }

        var battle = Assert.Single(facts, f => f.GetProperty("payload").GetProperty("action").GetProperty("type").GetString() == RunActionTypes.Battle)
            .GetProperty("payload");
        Assert.Equal(["boss.lich"], battle.GetProperty("facts").GetProperty("bossIds").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("Victory", battle.GetProperty("outcome").GetString());
        var start = Assert.Single(facts, f => f.GetProperty("payload").GetProperty("action").GetProperty("type").GetString() == RunActionTypes.StartRun)
            .GetProperty("payload");
        Assert.False(start.TryGetProperty("facts", out _));
        Assert.False(start.TryGetProperty("outcome", out _));
        // ReceivedAt is the action's server receipt (the API test FinalFactTests pins it equal to submitted_at on the real upload).
        var received = await worker.ScalarAsync<DateTime>("SELECT received_at FROM run_actions WHERE run_id = $1 AND seq = 2", run.RunId);
        Assert.Equal(new DateTimeOffset(received, TimeSpan.Zero), battle.GetProperty("receivedAt").GetDateTimeOffset());
    }

    // ---- F3, F4, F5 --------------------------------------------------------------------------------------------------

    /// <summary>F3 (acceptance scenario 1): a fact delivered twice is skipped by its event id; without that, the mark and the key hold.</summary>
    [Fact]
    public async Task Payout_DuplicateFact_PaysOnce()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await RunWithAPaidBossAsync(worker);
        Assert.Equal(10, await WalletAsync(worker, run.PlayerId));
        var messages = await VerifiedMessagesAsync(worker);

        var again = await worker.Payouts.HandleBatchAsync(messages, Ct);

        Assert.Equal([FactResults.Unused, FactResults.Duplicate], again);   // the start pays nothing; the battle was paid
        await worker.Economy.ExecuteAsync("DELETE FROM economy_processed_events");   // even without the consumer's own guard
        await worker.Payouts.HandleBatchAsync(messages, Ct);
        Assert.Equal(10, await WalletAsync(worker, run.PlayerId));
        Assert.Equal(1L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger"));
        Assert.Equal(1L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM completion_marks"));
        Assert.Equal(1, worker.Metrics.Count("rpg.economy_payouts", "result=granted"));
        Assert.Equal(1, worker.Metrics.Count("rpg.economy_payouts", "result=already_marked"));
    }

    /// <summary>
    /// I3 / F8 (moved here from the API's operator-reject test in PR 6, when Runs lost its wallet): a run's <c>RunRejected</c>
    /// never takes back what its verified prefix paid. The rejection cuts after the prefix, so the paid boss stays paid.
    /// </summary>
    [Fact]
    public async Task RunRejected_NeverTakesBackAVerifiedPayout()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await RunWithAPaidBossAsync(worker);
        Assert.Equal(10, await WalletAsync(worker, run.PlayerId));
        var battle = (await VerifiedMessagesAsync(worker)).Single(m =>
            JsonNode.Parse(m.Value)!["payload"]!["action"]!["type"]!.GetValue<string>() == RunActionTypes.Battle);
        var envelope = JsonNode.Parse(battle.Value)!.AsObject();   // the run's own envelope, retyped as its final fact
        envelope["eventId"] = Guid.NewGuid().ToString("D");
        envelope["type"] = FactTypes.RunRejected;
        envelope["payload"] = JsonSerializer.SerializeToNode(
            new RunRejected("Operator", 2, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow), Rpg.Contracts.Serialization.RpgJson.Options);
        var rejected = PayoutMessages(System.Text.Encoding.UTF8.GetString(battle.Key!), envelope.ToJsonString(), 10).Single();

        var results = await worker.Payouts.HandleBatchAsync([rejected], Ct);

        Assert.Equal([FactResults.Unused], results);   // read and left alone: not parked, not refused
        Assert.Equal(10, await WalletAsync(worker, run.PlayerId));
        Assert.Equal(["released"], await worker.Economy.StringsAsync("SELECT status FROM wallet_ledger"));
        Assert.Equal(1L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM completion_marks"));
    }

    /// <summary>F4 (acceptance scenario 2): the consumer dies after its Postgres commit, before its offset commit: read again, skipped.</summary>
    [Fact]
    public async Task PayoutConsumer_KilledAfterCommit()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        await kafka.EnsureFactTopicsAsync(worker);
        worker.AutoPay = false;
        var run = await RunWithAPaidBossAsync(worker);
        Assert.Equal(0, await WalletAsync(worker, run.PlayerId));   // nothing paid without the consumer
        var kills = 0;
        worker.Payouts.AfterCommitHook = () => Interlocked.Increment(ref kills) == 1
            ? throw new InvalidOperationException("killed after the commit")
            : Task.CompletedTask;
        await worker.PayoutConsumer.StartAsync(Ct);

        foreach (var message in await VerifiedMessagesAsync(worker))
        {
            await kafka.ProduceFactAsync(message);
        }

        await kafka.WaitUntilAsync(() => Task.FromResult(worker.Metrics.Count("rpg.economy_consumer_events", "result=duplicate") >= 1),
            "the paid fact read again");
        Assert.Equal(10, await WalletAsync(worker, run.PlayerId));
        Assert.Equal(1L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger"));
        Assert.True(kills >= 2);   // (the first payout's metrics died with the consumer: they are recorded after the commit)
    }

    /// <summary>
    /// F5: the group replays the whole history after the cutover (its processed events empty). Battles already paid hit the
    /// marks and ledger keys; a fact from before 4h has no <c>Facts</c> and pays nothing.
    /// </summary>
    [Fact]
    public async Task Payout_ReplayFromZero_NoDoublePay()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await RunWithAPaidBossAsync(worker);
        var messages = await VerifiedMessagesAsync(worker);
        await worker.Economy.ExecuteAsync("DELETE FROM economy_processed_events");
        // A pre-4h copy of the battle's fact (another event id, no facts or outcome): what the topic holds from before.
        var battle = messages.Single(m => JsonNode.Parse(m.Value)!["payload"]!["action"]!["type"]!.GetValue<string>() == RunActionTypes.Battle);
        var old = JsonNode.Parse(battle.Value)!.AsObject();
        old["payload"]!.AsObject().Remove("facts");
        old["payload"]!.AsObject().Remove("outcome");
        var oldId = Guid.NewGuid();
        old["eventId"] = oldId.ToString("D");
        var legacy = battle with
        {
            Value = System.Text.Encoding.UTF8.GetBytes(old.ToJsonString()),
            Headers = [.. battle.Headers.Where(h => h.Key != FactTopics.MessageIdHeader),
                new(FactTopics.MessageIdHeader, System.Text.Encoding.UTF8.GetBytes(oldId.ToString("D")))],
        };

        var results = await worker.Payouts.HandleBatchAsync([legacy, .. messages], Ct);

        Assert.DoesNotContain(FactResults.Duplicate, results);   // every fact was read again
        Assert.Equal(10, await WalletAsync(worker, run.PlayerId));
        Assert.Equal(1L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger"));
        Assert.Equal(1, worker.Metrics.Count("rpg.economy_payouts", "result=no_facts"));
        Assert.Equal(1, worker.Metrics.Count("rpg.economy_payouts", "result=already_marked"));
    }

    /// <summary>F20: a fact of a version this consumer does not read is refused (parked by the host), never paid from what binds.</summary>
    [Fact]
    public async Task Payout_AnUnknownVersion_IsRefused_NotPaid()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        worker.AutoPay = false;
        var run = await RunWithAPaidBossAsync(worker);
        var battle = (await VerifiedMessagesAsync(worker)).Single(m =>
            JsonNode.Parse(m.Value)!["payload"]!["action"]!["type"]!.GetValue<string>() == RunActionTypes.Battle);
        var v2 = JsonNode.Parse(battle.Value)!.AsObject();
        v2["schemaVersion"] = 2;
        var message = battle with { Value = System.Text.Encoding.UTF8.GetBytes(v2.ToJsonString()) };

        await Assert.ThrowsAsync<NotSupportedException>(() => worker.Payouts.HandleBatchAsync([message], Ct));

        Assert.Equal(0, await WalletAsync(worker, run.PlayerId));
        Assert.Equal(0L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM economy_processed_events"));
    }

    /// <summary>
    /// Review round 4 (PR 3): an ActionVerified without a payload or an action, or a battle action without its battle, is
    /// parked (poison), never committed as "unused": a battle that might be paid is not dropped silently.
    /// </summary>
    [Theory]
    [InlineData("payload")]
    [InlineData("action")]
    [InlineData("battle")]
    public async Task Payout_AFactWithoutItsBattle_IsParked_NotDropped(string missing)
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        worker.AutoPay = false;
        var run = await RunWithAPaidBossAsync(worker);
        var battle = (await VerifiedMessagesAsync(worker)).Single(m =>
            JsonNode.Parse(m.Value)!["payload"]!["action"]!["type"]!.GetValue<string>() == RunActionTypes.Battle);
        var broken = JsonNode.Parse(battle.Value)!.AsObject();
        switch (missing)
        {
            case "payload": broken["payload"] = null; break;
            case "action": broken["payload"]!["action"] = null; break;
            default: broken["payload"]!["action"]!["battle"] = null; break;
        }

        var message = battle with { Value = System.Text.Encoding.UTF8.GetBytes(broken.ToJsonString()) };

        await Assert.ThrowsAsync<PoisonFactException>(() => worker.Payouts.HandleBatchAsync([message], Ct));
        Assert.Equal(0, await WalletAsync(worker, run.PlayerId));
        Assert.Equal(0L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM economy_processed_events"));
    }

    /// <summary>
    /// Review (PR 3, user 2026-12-07): a Verified battle whose stored verdict's facts do not read goes out without Facts (the
    /// run is not held) and pays nothing, and Runs counts it (rpg_verdict_facts_unreadable_total, after the commit) for the
    /// alert and the hand-credit runbook.
    /// </summary>
    [Fact]
    public async Task UnreadableVerdictFacts_AreCounted_AndPayNothing()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        worker.AutoPay = false;
        var run = await RunWithAPaidBossAsync(worker);
        await worker.ExecuteAsync(
            $$"""
              UPDATE battle_sessions SET verdict = jsonb_set(verdict, '{facts}', '{"bossIds": 5}') WHERE run_id = '{{run.RunId}}';
              DELETE FROM outbox WHERE type = '{{FactTypes.ActionVerified}}';
              """);
        var verifiedSeq = await worker.ScalarAsync<int>("SELECT verified_seq FROM runs WHERE run_id = $1", run.RunId);

        long unreadable = 0;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == FactMetrics.MeterName && instrument.Name == "rpg.verdict_facts_unreadable")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref unreadable, value));
        listener.Start();

        using (var tally = FactTally.Begin())
        {
            await using var connection = await worker.Data.OpenConnectionAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await RunFacts.ActionsVerifiedAsync(connection, transaction, run.PlayerId, run.RunId, 1, verifiedSeq,
                DateTimeOffset.UtcNow, Ct);
            Assert.Equal(0, Interlocked.Read(ref unreadable));   // counted once committed
            await transaction.CommitAsync(Ct);
            tally.Commit();
        }

        Assert.Equal(1, Interlocked.Read(ref unreadable));
        var battle = (await VerifiedMessagesAsync(worker)).Single(m =>
            JsonNode.Parse(m.Value)!["payload"]!["action"]!["type"]!.GetValue<string>() == RunActionTypes.Battle);
        Assert.Null(JsonNode.Parse(battle.Value)!["payload"]!["facts"]);
        Assert.Equal("Victory", JsonNode.Parse(battle.Value)!["payload"]!["outcome"]!.GetValue<string>());
        await worker.Payouts.HandleBatchAsync([battle], Ct);
        Assert.Equal(0, await WalletAsync(worker, run.PlayerId));
    }

    /// <summary>
    /// Review (PR 3): the one-time backfill (G12) re-emits history from before the cutover, which the old path paid. Its facts
    /// carry no Facts or Outcome (F5's "pre-4h facts"), so they pay nothing, whatever marks exist.
    /// </summary>
    [Fact]
    public async Task TheBackfill_WritesNoFacts_SoItPaysNothing()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        worker.AutoPay = false;
        var run = await RunWithAPaidBossAsync(worker);
        await worker.ExecuteAsync("DELETE FROM outbox WHERE type <> 'VerifyStepJob'");   // as if the run were from before the cutover

        await using (var connection = await worker.Data.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await RunFacts.BackfillRunAsync(connection, transaction, run.RunId, DateTimeOffset.UtcNow.AddMinutes(1), DateTimeOffset.UtcNow, Ct);
            await transaction.CommitAsync(Ct);
        }

        var messages = await VerifiedMessagesAsync(worker);
        Assert.Contains(messages, m => JsonNode.Parse(m.Value)!["payload"]!["action"]!["type"]!.GetValue<string>() == RunActionTypes.Battle);
        Assert.All(messages, m => Assert.Null(JsonNode.Parse(m.Value)!["payload"]!["facts"]));
        await worker.Payouts.HandleBatchAsync(messages, Ct);
        Assert.Equal(0, await WalletAsync(worker, run.PlayerId));
        Assert.Equal(1, worker.Metrics.Count("rpg.economy_payouts", "result=no_facts"));
    }

    // ---- F6: the deploy -------------------------------------------------------------------------------------------

    /// <summary>
    /// F6: a pending row at the PR 3 deploy. Migration 0021 voids it as superseded and frees its key; the one-time copy (E12,
    /// PR 4b) carries the voided row to Economy; the battle's ActionVerified (written later, with facts) pays it once there,
    /// under the original key.
    /// </summary>
    [Fact]
    public async Task Pending_Superseded_PaidOnceByFact()
    {
        var database = await stack.NewDatabaseAsync();
        var player = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var battleId = $"{runId:D}/f0/c2";
        var key = $"mark:{battleId}:warrior:boss/boss.lich";
        await using (var data = NpgsqlDataSource.Create(database))
        await using (var connection = await data.OpenConnectionAsync(Ct))
        {
            // The schema as PR 2 left it (0001..0020), with one pending row of the old path.
            await ExecuteAsync(connection, "CREATE TABLE schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL)");
            foreach (var (name, sql) in MigrationRunner.Scripts.Where(s => string.CompareOrdinal(s.Name, "0021") < 0))
            {
                await using var script = await connection.BeginTransactionAsync(Ct);   // as the runner applies them
                await ExecuteAsync(connection, sql);
                await ExecuteAsync(connection, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', now())");
                await script.CommitAsync(Ct);
            }

            await ExecuteAsync(connection, $"INSERT INTO players (player_id, display_name, created_at) VALUES ('{player}', 'p', now())");
            await ExecuteAsync(connection,
                "INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, current_floor, last_seq, started_at) " +
                $"VALUES ('{runId}', '{player}', 'r', 'descent', ARRAY['warrior'], 'Active', 0, 2, now())");
            await ExecuteAsync(connection,
                "INSERT INTO run_actions (run_id, seq, floor, type, action, state_hash, played_at, received_at) " +
                $"VALUES ('{runId}', 2, 0, 'battle', '{{}}'::jsonb, 'h', now(), now())");
            await ExecuteAsync(connection,
                "INSERT INTO battle_sessions (battle_id, run_id, run_seq, seed, ruleset_version, conditions, action_log, status, verdict, submitted_at, verified_at) " +
                $"VALUES ('{battleId}', '{runId}', 2, 1, 'r', '{{}}'::jsonb, '{{}}'::jsonb, 'Verified', '{{}}'::jsonb, now(), now())");
            await ExecuteAsync(connection,
                "INSERT INTO reward_rules (challenge_id, currency, amount, version, effective_from, created_by) " +
                "VALUES ('boss/boss.lich', 'gems', 10, 1, '2000-01-01T00:00:00Z', 'test')");
            await ExecuteAsync(connection,
                "INSERT INTO wallet_ledger (player_id, currency, delta, reason, ref_battle_id, idempotency_key, challenge_id, rule_version, " +
                $"cycle_key, status, character_id) VALUES ('{player}', 'gems', 10, 'completion_mark', '{battleId}', '{key}', 'boss/boss.lich', 1, " +
                "'once', 'pending', 'warrior')");
            // Then the schema the cutover copied from: up to 0022 (0023, PR 6, drops these tables once Economy has its copy).
            foreach (var (name, sql) in MigrationRunner.Scripts.Where(s => string.CompareOrdinal(s.Name, "0021") >= 0 && string.CompareOrdinal(s.Name, "0023") < 0))
            {
                await using var script = await connection.BeginTransactionAsync(Ct);
                await ExecuteAsync(connection, sql);
                await ExecuteAsync(connection, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', now())");
                await script.CommitAsync(Ct);
            }
        }

        // The cutover (spec economy-split E12): Economy's database filled once from the Runs database, by the production copy.
        var economy = await stack.NewDatabaseAsync();
        await using (var target = NpgsqlDataSource.Create(economy))
        {
            await Rpg.EconomyApi.CopyCommand.RunAsync(database, target,
                new Rpg.EconomyApi.EconomyMigrations(target, NullLogger<Rpg.EconomyApi.EconomyMigrations>.Instance), TimeProvider.System,
                NullLogger.Instance, Ct);
        }

        await using var worker = await WorkerHarness.CreateAsync(stack, postgres: database, economy: economy);
        Assert.Equal([$"voided|superseded|{key}#voided:"], (await worker.Economy.StringsAsync(
                "SELECT status || '|' || void_reason || '|' || idempotency_key FROM wallet_ledger"))   // Runs' 0021, copied over
            .Select(k => k[..(k.IndexOf("#voided:", StringComparison.Ordinal) + "#voided:".Length)]));
        var fact = new ActionVerified(0, 2, 0, new RunAction(RunActionTypes.Battle, 0, Cell: 2,
                Battle: new BattleSubmission(battleId, null!, null!)), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            Lich, BattleOutcome.Victory);

        for (var i = 0; i < 2; i++)
        {
            await using var connection = await worker.EconomyData.OpenConnectionAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await worker.Payouts.PayBattleAsync(connection, transaction, FactIds.Verified(runId, 2), player, runId, battleId, fact,
                DateTimeOffset.UtcNow, Ct);
            await transaction.CommitAsync(Ct);
        }

        Assert.Equal(10, await WalletAsync(worker, player));
        Assert.Equal(["released|" + key], await worker.Economy.StringsAsync(
            "SELECT status || '|' || idempotency_key FROM wallet_ledger WHERE status = 'released'"));
        Assert.Equal(1L, await worker.Economy.ScalarAsync<long>("SELECT count(*) FROM completion_marks"));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    // ---- F8 ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// F8: a rollback after a battle was verified and paid cannot unpay it (the rollback starts after the verified prefix); a
    /// battle in the rolled-back tail was never ActionVerified, so it was never paid.
    /// </summary>
    [Fact]
    public async Task Rollback_NeverTouchesPaidBattles()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        var run = await VerifiedStartAsync(worker);
        await worker.UploadAsync(run, 2, RunActionTypes.Battle, snapshot: true);                    // step 1: the lich
        await worker.UploadAsync(run, 3, RunActionTypes.NextFloor, snapshot: true);                 // step 2: rejected
        await worker.UploadAsync(run, 4, RunActionTypes.Battle, snapshot: true, floor: 1);          // step 3: the golem
        worker.StepRunner.Facts = Golem;
        await worker.Steps.ProcessAsync(StepJobOf(run, 3), Ct);                                      // verified, waiting
        worker.StepRunner.Facts = Lich;
        await worker.Steps.ProcessAsync(StepJobOf(run, 1), Ct);                                      // in the prefix: paid
        Assert.Equal(10, await WalletAsync(worker, run.PlayerId));
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Rejected(StepMismatchReason.StateHashMismatch, seq: 3));

        await worker.Steps.ProcessAsync(StepJobOf(run, 2), Ct);

        var state = await worker.RunStateAsync(run);
        Assert.Equal((1, 2), (state.Epoch, state.VerifiedSeq));   // rolled back to just after the paid battle
        Assert.Equal(10, await WalletAsync(worker, run.PlayerId));
        Assert.Equal([$"released|{BattleId(run, 0, 2)}"], await worker.Economy.StringsAsync("SELECT status || '|' || ref_battle_id FROM wallet_ledger"));
        Assert.Equal(["boss/boss.lich"], await worker.Economy.StringsAsync("SELECT challenge_id FROM completion_marks"));
        Assert.Equal(0L, await worker.ScalarAsync<long>(
            "SELECT count(*) FROM outbox WHERE type = $1 AND payload::text LIKE '%' || $2 || '%'", FactTypes.ActionVerified, BattleId(run, 1, 4)));
    }
}
