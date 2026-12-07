using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Ops;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Verification;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec economy-split E19 (PR 3): every ended run gets exactly one final fact, <c>RunVerified</c> or <c>RunRejected</c>, through
/// the guarded <c>runs.final_fact</c> (F25), and an operator closes a run stuck on a dead-lettered step (F26). Also the pin of
/// 3.1: a battle's <c>ActionVerified.ReceivedAt</c> (its action's <c>received_at</c>) equals its <c>submitted_at</c>.
/// </summary>
[Collection(StackCollection.Name)]
public class FinalFactTests(StackFixture stack)
{
    private static readonly RunStartRequest Start =
        new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"], Session: null);

    private static readonly Dictionary<string, string?> Ops = new()
    {
        ["Outbox:Enabled"] = "false",
        ["Monitors:Interval"] = "01:00:00",
        ["Verdicts:Enabled"] = "false",
        ["EconomyRuns:Enabled"] = "false",
        ["Test:Admins:0"] = "operator",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpClient Http(ApiFactory factory, string player)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", Token(factory, player));
        return http;
    }

    /// <summary>
    /// Review round 4 (PR 3): settlement switched off pauses every payout (user 2026-12-07), the redrive of parked payout facts
    /// too: 409, nothing redriven.
    /// </summary>
    [Fact]
    public async Task TheEconomyRedrive_IsRefused_WhilePayoutsArePaused()
    {
        var settings = new Dictionary<string, string?>(Ops) { ["Settlement:Enabled"] = "false" };
        await using var factory = await ApiFactory.RunsAsync(stack, settings: settings);
        using var response = await Http(factory, "operator").PostAsJsonAsync("/api/v1/admin/economy-runs/redrive",
            new ParkedRedriveRequest(), Ct);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    /// <summary>
    /// F26 (PR 3 review, user 2026-12-07): ended runs with a step dead-lettered for good and no final fact are counted for the
    /// gauge and listed for ops, oldest end first, paged; a run still in play (redrivable), one without a dead letter and one
    /// the operator closed are not.
    /// </summary>
    [Fact]
    public async Task RunsAwaitingFinalFact_AreCounted_AndListedOldestFirst()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Ops);
        var older = await (await ClientAsync(factory, "alice")).StartFencedRunAsync(Start, Ct);
        var newer = await (await ClientAsync(factory, "bob")).StartFencedRunAsync(Start, Ct);
        var clean = await (await ClientAsync(factory, "carol")).StartFencedRunAsync(Start, Ct);
        var playing = await (await ClientAsync(factory, "dave")).StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory,
            $"""
             UPDATE run_steps SET dead_lettered_at = now(), dead_letter_reason = 'attempts'
               WHERE run_id IN ('{older.RunId}', '{newer.RunId}', '{playing.RunId}');
             UPDATE runs SET status = 'Abandoned', ended_at = now() - interval '2 hours' WHERE run_id = '{older.RunId}';
             UPDATE runs SET status = 'Lost', ended_at = now() - interval '1 hour' WHERE run_id = '{newer.RunId}';
             UPDATE runs SET status = 'Abandoned', ended_at = now() WHERE run_id = '{clean.RunId}';
             """);
        var store = factory.Services.GetRequiredService<Rpg.GameServerApi.Runs.RunStore>();
        Assert.Equal(2L, await store.AwaitingFinalFactCountAsync(Ct));
        await factory.Services.GetRequiredService<Rpg.GameServerApi.Battle.BattleVerifyMonitor>().CountOnceAsync(Ct);

        const string route = "/api/v1/admin/runs/awaiting-final-fact";
        using (var player = await Http(factory, "alice").GetAsync(route, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, player.StatusCode);
        }

        var operatorHttp = Http(factory, "operator");
        foreach (var bad in new[] { "?limit=0", "?limit=501", "?after=junk" })
        {
            using var refused = await operatorHttp.GetAsync(route + bad, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        var first = (await operatorHttp.GetFromJsonAsync<RunsAwaitingFinalFactResponse>(route + "?limit=1", Rpg.Contracts.Serialization.RpgJson.Options, Ct))!;
        var only = Assert.Single(first.Runs);
        Assert.Equal(older.RunId, only.RunId.ToString());
        Assert.Equal("Abandoned", only.Status);
        Assert.Equal("attempts", only.DeadLetterReason);
        Assert.NotNull(first.Next);
        var second = (await operatorHttp.GetFromJsonAsync<RunsAwaitingFinalFactResponse>(
            $"{route}?limit=1&after={first.Next}", Rpg.Contracts.Serialization.RpgJson.Options, Ct))!;
        Assert.Equal(newer.RunId, Assert.Single(second.Runs).RunId.ToString());
        var third = (await operatorHttp.GetFromJsonAsync<RunsAwaitingFinalFactResponse>(
            $"{route}?limit=1&after={second.Next}", Rpg.Contracts.Serialization.RpgJson.Options, Ct))!;
        Assert.Empty(third.Runs);
        Assert.Null(third.Next);

        using (var rejected = await RejectAsync(factory, older.RunId))
        {
            Assert.Equal(HttpStatusCode.NoContent, rejected.StatusCode);
        }

        Assert.Equal(1L, await store.AwaitingFinalFactCountAsync(Ct));
    }

    /// <summary>
    /// I3 / F8 (PR 3 review, user 2026-12-07): the operator reject cuts after the verified prefix and never below it. The
    /// prefix's actions and its verified battle stay, the wallet is untouched, the verified seq does not move; only the tail
    /// is archived.
    /// </summary>
    [Fact]
    public async Task OperatorReject_NeverTouchesTheVerifiedPrefix()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Ops);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Battle(run.RunId, 2), RunLog.Room(3), RunLog.Room(4)), Ct);
        await ExecuteAsync(factory,
            $"""
             UPDATE runs SET verified_seq = 2 WHERE run_id = '{run.RunId}';
             UPDATE battle_sessions SET status = 'Verified', verdict = '{"{}"}' WHERE run_id = '{run.RunId}' AND run_seq = 2;
             INSERT INTO wallets (player_id, gems, account_version, updated_at)
               SELECT player_id, 10, 1, now() FROM runs WHERE run_id = '{run.RunId}';
             """);

        using (var rejected = await RejectAsync(factory, run.RunId))
        {
            Assert.Equal(HttpStatusCode.NoContent, rejected.StatusCode);
        }

        Assert.Equal(["1", "2"], await ListAsync(factory, $"SELECT seq::text FROM run_actions WHERE run_id = '{run.RunId}' ORDER BY seq"));
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM battle_sessions WHERE run_id = '{run.RunId}' AND run_seq = 2 AND status = 'Verified'"));
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM runs WHERE run_id = '{run.RunId}' AND verified_seq = 2 AND status = 'Rejected'"));
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM run_rollbacks WHERE run_id = '{run.RunId}' AND rollback_to_seq = 2 AND voided_actions = 2 AND voided_battles = 0"));
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM wallets w JOIN runs r ON r.player_id = w.player_id WHERE r.run_id = '{run.RunId}' AND w.gems = 10"));
    }

    private static Task<HttpResponseMessage> RejectAsync(ApiFactory factory, string runId, string who = "operator") =>
        Http(factory, who).PostAsJsonAsync($"/api/v1/admin/runs/{runId}/reject", new RunRejectRequest("stuck on a dead letter"), Ct);

    private static Task<long> FinalFactsAsync(ApiFactory factory, string runId) => ScalarAsync(factory,
        $"SELECT count(*) FROM outbox WHERE type IN ('{FactTypes.RunVerified}', '{FactTypes.RunRejected}') AND payload->>'runId' = '{runId}'");

    /// <summary>F26: a step dead-lettered for good leaves the run undecided; the operator rejects it: Rejected, one RunRejected.</summary>
    [Fact]
    public async Task FinalFact_OperatorReject()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Ops);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.Battle(run.RunId, 3), RunLog.NextFloor(4)), Ct);
        await ExecuteAsync(factory, $"UPDATE run_steps SET dead_lettered_at = now(), dead_letter_reason = 'attempts' WHERE run_id = '{run.RunId}'");
        Assert.Equal(0L, await FinalFactsAsync(factory, run.RunId));   // undecided

        using (var player = await RejectAsync(factory, run.RunId, "alice"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, player.StatusCode);
        }

        using (var unknown = await RejectAsync(factory, Guid.NewGuid().ToString()))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        using (var response = await RejectAsync(factory, run.RunId))
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM runs WHERE run_id = '{run.RunId}' AND status = 'Rejected' AND final_fact = 'rejected' AND rollback_reason = 'Operator' AND ended_at IS NOT NULL"));
        Assert.Equal(0L, await ScalarAsync(factory, $"SELECT count(*) FROM run_steps WHERE run_id = '{run.RunId}' AND status = 'Pending'"));
        // The verifier's terminal rollback: the tail after the verified prefix (here all of it) archived, epoch 1, one
        // run_rollbacks row with reason Operator, and the undecided battle archived (never left Submitted, never paid).
        Assert.Equal(0L, await ScalarAsync(factory, $"SELECT count(*) FROM battle_sessions WHERE run_id = '{run.RunId}'"));
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM battle_sessions_voided WHERE run_id = '{run.RunId}' AND status = 'Submitted'"));
        Assert.Equal(0L, await ScalarAsync(factory, $"SELECT count(*) FROM run_actions WHERE run_id = '{run.RunId}'"));
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM run_rollbacks WHERE run_id = '{run.RunId}' AND reason = 'Operator' AND terminal AND epoch = 1 AND voided_actions = 4 AND voided_battles = 1"));
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM runs WHERE run_id = '{run.RunId}' AND epoch = 1 AND last_seq = 0"));
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM outbox WHERE type = '{FactTypes.RunRolledBack}'"));
        var refused = await Assert.ThrowsAsync<Rpg.Client.GameServerApiException>(() =>
            client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Room(5)), Ct));
        Assert.Equal(ApiErrors.RunRolledBack, refused.ErrorCode);   // the client is told 1108 (reason Operator), as for any rejection
        var rejected = JsonDocument.Parse((await ListAsync(factory,
            $"SELECT payload::text FROM outbox WHERE type = '{FactTypes.RunRejected}'")).Single()).RootElement;
        Assert.Equal(FactIds.RunRejected(Guid.Parse(run.RunId)), rejected.GetProperty("eventId").GetGuid());
        Assert.Equal(RunRejectedReasons.Operator, rejected.GetProperty("payload").GetProperty("reason").GetString());
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM outbox WHERE type = '{FactTypes.RunEnded}' AND payload->'payload'->>'status' = 'Rejected' AND payload->>'runId' = '{run.RunId}'"));

        using (var again = await RejectAsync(factory, run.RunId))   // the run is final: refused, nothing written twice
        {
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            var problem = await again.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal(ApiErrors.RunAlreadyFinal, problem.GetProperty("errorCode").GetInt32());
            Assert.Equal("rejected", problem.GetProperty("finalFact").GetString());
        }

        Assert.Equal(1L, await FinalFactsAsync(factory, run.RunId));
    }

    /// <summary>
    /// F25: two paths reach the final fact at once (the aggregator verifying a finished run, an operator rejecting it). The
    /// guarded column lets one write: the reject waits for the run row, finds it verified, and is refused (a verified run is
    /// never taken back, I3).
    /// </summary>
    [Fact]
    public async Task FinalFact_ExactlyOnce()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Ops);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var runId = Guid.Parse(run.RunId);
        // A run abandoned before any upload whose genesis step is verified: complete, so RunVerified is due.
        await ExecuteAsync(factory, $"UPDATE run_steps SET status = 'Verified', verdict = '{{}}'::jsonb WHERE run_id = '{run.RunId}' AND kind = 'genesis'");
        await ExecuteAsync(factory, $"UPDATE runs SET status = 'Abandoned', ended_at = now() WHERE run_id = '{run.RunId}'");

        var data = factory.Services.GetRequiredService<NpgsqlDataSource>();
        Task<HttpResponseMessage> reject;
        await using (var connection = await data.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            Assert.True(await RunFacts.RunVerifiedIfCompleteAsync(connection, transaction, runId, DateTimeOffset.UtcNow, Ct));
            reject = RejectAsync(factory, run.RunId);   // waits on the run row the claim locked
            await Task.Delay(500, Ct);
            Assert.False(reject.IsCompleted);
            await transaction.CommitAsync(Ct);
        }

        using (var response = await reject)
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }

        await using (var connection = await data.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            Assert.False(await RunFacts.RunVerifiedIfCompleteAsync(connection, transaction, runId, DateTimeOffset.UtcNow, Ct));   // again: a no-op
            await transaction.CommitAsync(Ct);
        }

        Assert.Equal(1L, await FinalFactsAsync(factory, run.RunId));
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM outbox WHERE type = '{FactTypes.RunVerified}'"));
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM runs WHERE run_id = '{run.RunId}' AND status = 'Abandoned' AND final_fact = 'verified'"));
    }

    /// <summary>
    /// I3: a run verified to its end is never rejected, even when its RunVerified is not written yet (a run from before the fact
    /// cutover that the backfill has not reached, so final_fact is still null).
    /// </summary>
    [Fact]
    public async Task OperatorReject_ACompleteRunWithoutItsFinalFact_IsRefused()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Ops);
        var client = await ClientAsync(factory, "alice");
        var won = await client.StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory, $"UPDATE runs SET status = 'Won', ended_at = now(), verified_seq = 3, last_seq = 3 WHERE run_id = '{won.RunId}'");

        using var response = await RejectAsync(factory, won.RunId);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("Won", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("status").GetString());
        Assert.Equal(0L, await FinalFactsAsync(factory, won.RunId));
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM runs WHERE run_id = '{won.RunId}' AND status = 'Won' AND final_fact IS NULL"));

        // A run abandoned before any upload is verified by its genesis step (the shared check): refused too.
        var abandoned = await (await ClientAsync(factory, "bob")).StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory, $"UPDATE run_steps SET status = 'Verified', verdict = '{{}}'::jsonb WHERE run_id = '{abandoned.RunId}' AND kind = 'genesis'");
        await ExecuteAsync(factory, $"UPDATE runs SET status = 'Abandoned', ended_at = now() WHERE run_id = '{abandoned.RunId}'");
        using (var genesis = await RejectAsync(factory, abandoned.RunId))
        {
            Assert.Equal(HttpStatusCode.Conflict, genesis.StatusCode);
        }
    }

    /// <summary>
    /// Spec economy-split 3.1 (the pin): the payout's cycle is decided at the battle's server receipt. Economy reads it from
    /// <c>ActionVerified.ReceivedAt</c> (the action's <c>received_at</c>), the old path read <c>battle_sessions.submitted_at</c>:
    /// the real upload writes both from one clock reading.
    /// </summary>
    [Fact]
    public async Task ABattlesReceivedAt_IsItsSubmittedAt()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Ops);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.Battle(run.RunId, 3)), Ct);

        Assert.Equal(1L, await ScalarAsync(factory,
            $"""
            SELECT count(*) FROM run_actions a JOIN battle_sessions b ON b.run_id = a.run_id AND b.run_seq = a.seq
            WHERE a.run_id = '{run.RunId}' AND a.received_at = b.submitted_at
            """));
    }

    private static async Task<List<string>> ListAsync(ApiFactory factory, string sql)
    {
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
