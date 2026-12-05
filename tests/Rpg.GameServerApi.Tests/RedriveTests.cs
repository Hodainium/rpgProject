using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Contracts.Battle;
using Rpg.GameServerApi.Ops;
using Rpg.GameServerApi.Outbox;
using Rpg.GameServerApi.Tests.Infrastructure;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Review fix (2026-11-09): the operator's way back from a dead letter. Dead-lettered outbox rows (a permanent failure fixed
/// by hand) and dead-lettered verification steps (F8, F24) go back to work; only with the ops-admin role.
/// </summary>
[Collection(StackCollection.Name)]
public class RedriveTests(StackFixture stack)
{
    private static readonly Dictionary<string, string?> Ops = new()
    {
        ["Outbox:Enabled"] = "false",
        ["Monitors:Interval"] = "01:00:00",
        ["Test:Admins:0"] = "operator",
    };

    private static readonly Rpg.Contracts.Runs.RunStartRequest Start =
        new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"], Session: null);   // the session is added per call (AccountTestExtensions.StartFencedRunAsync)

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpClient Http(ApiFactory factory, string player)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", Token(factory, player));
        return http;
    }

    [Fact]
    public async Task Redrive_NeedsTheOpsAdminRole()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Ops);

        using var outbox = await Http(factory, "alice").PostAsJsonAsync("/api/v1/admin/outbox/redrive", new RedriveRequest(), Ct);
        using var steps = await Http(factory, "alice").PostAsJsonAsync("/api/v1/admin/steps/redrive", new RedriveRequest(), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, outbox.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, steps.StatusCode);
    }

    [Fact]
    public async Task OutboxRedrive_MakesDeadLetteredRowsLeasableAgain_AndRefusesTheRabbitDestination()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Ops);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);   // writes the genesis job (kafka) to the outbox
        await ExecuteAsync(factory,
            // The step job only: the start's RunStarted fact (spec game-analytics) is not what this test parks.
            "UPDATE outbox SET dead_lettered_at = now(), dead_letter_reason = 'attempts', attempts = 20 WHERE published_at IS NULL AND topic = 'verify.steps'");

        using var rabbit = await Http(factory, "operator").PostAsJsonAsync("/api/v1/admin/outbox/redrive",
            new RedriveRequest(Destination: "rabbit"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, rabbit.StatusCode);   // spec kafka-jobs 3: the destination is gone
        Assert.Equal(1L, await ScalarAsync(factory, "SELECT count(*) FROM outbox WHERE dead_lettered_at IS NOT NULL"));
        using var kafka = await Http(factory, "operator").PostAsJsonAsync("/api/v1/admin/outbox/redrive",
            new RedriveRequest(Destination: "kafka"), Ct);

        Assert.Equal(1, (await kafka.Content.ReadFromJsonAsync<RedriveResponse>(Ct))!.Rows);
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM outbox WHERE dead_lettered_at IS NOT NULL"));
        var leased = await factory.Services.GetRequiredService<OutboxStore>().LeaseAsync(10, TimeSpan.FromSeconds(30),
            DateTimeOffset.UtcNow, Ct);
        var job = Assert.Single(leased, r => r.Topic == VerifyTopics.Steps);
        Assert.Equal($"{run.RunId}/0/0", job.Key);
        Assert.Equal(1, job.Attempts);   // counted from zero again
    }

    /// <summary>Spec kafka-jobs 3 (Postgres): a RabbitMQ step job dead-lettered before the switch comes back as a Kafka row.</summary>
    [Fact]
    public async Task OutboxRedrive_BringsAnOldDeadRabbitStepJobBack_AsAKafkaRow()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Ops);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory,
            "UPDATE outbox SET dead_lettered_at = now(), dead_letter_reason = 'old', destination = 'rabbit', topic = 'segment' WHERE published_at IS NULL AND type = 'VerifyStepJob'");
        await ExecuteAsync(factory,
            "INSERT INTO outbox (id, destination, topic, key, type, payload, dead_lettered_at, dead_letter_reason) VALUES (gen_random_uuid(), 'rabbit', 'battle', 'r/f0/c2', 'VerifyBattleJob', '{}', now(), 'kafka-jobs: a legacy battle job has no topic (K8)')");

        using var redrive = await Http(factory, "operator").PostAsJsonAsync("/api/v1/admin/outbox/redrive", new RedriveRequest(), Ct);

        Assert.Equal(1, (await redrive.Content.ReadFromJsonAsync<RedriveResponse>(Ct))!.Rows);
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM outbox WHERE key = '{run.RunId}/0/0' AND destination = 'kafka' AND topic = 'verify.steps' AND dead_lettered_at IS NULL"));
        Assert.Equal(1L, await ScalarAsync(factory,   // review fix: a legacy battle job stays parked (it has no topic, K8)
            "SELECT count(*) FROM outbox WHERE key = 'r/f0/c2' AND destination = 'rabbit' AND dead_lettered_at IS NOT NULL"));
    }

    [Fact]
    public async Task StepRedrive_ClearsTheDeadLetter_AndWritesAFreshJob_ButNeverForAnEndedRun()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Ops);
        var alice = await ClientAsync(factory, "alice");
        var bob = await ClientAsync(factory, "bob");
        var live = await alice.StartFencedRunAsync(Start, Ct);
        var ended = await bob.StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory,
            "UPDATE run_steps SET dead_lettered_at = now(), dead_letter_reason = 'attempts', attempts = 5");
        await ExecuteAsync(factory, $"UPDATE runs SET status = 'Lost' WHERE run_id = '{ended.RunId}'");

        using var response = await Http(factory, "operator").PostAsJsonAsync("/api/v1/admin/steps/redrive",
            new RedriveRequest(), Ct);

        Assert.Equal(1, (await response.Content.ReadFromJsonAsync<RedriveResponse>(Ct))!.Rows);
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM run_steps WHERE run_id = '{live.RunId}' AND dead_lettered_at IS NULL AND attempts = 0"
            + " AND requeued_at IS NOT NULL AND requeues = 0"));   // marked rewritten (the pickup timer), the sweeper's backoff untouched
        Assert.Equal(2L, await ScalarAsync(factory,
            $"SELECT count(*) FROM outbox WHERE type = 'VerifyStepJob' AND key = '{live.RunId}/0/0'"));   // the original and the fresh job
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM run_steps WHERE run_id = '{ended.RunId}' AND dead_lettered_at IS NOT NULL"));
    }

    private static async Task ExecuteAsync(ApiFactory factory, string sql)
    {
        await using var command = factory.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
