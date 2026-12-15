using System.Net;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Tests.Infrastructure;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;
using Testcontainers.Redpanda;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec kafka-jobs F3 (acceptance scenario 3, the API half): Kafka down during uploads. Has its own containers because it
/// pauses the broker (a paused container keeps its address; connections hang as on a real outage). Uploads keep committing
/// (Postgres decides), the relay's produce fails within message.timeout.ms and the rows back off; readiness reports Kafka
/// Unhealthy; once the broker is back every job is published, each exactly once per outbox row.
/// </summary>
public class KafkaRecoveryTests : IAsyncLifetime
{
    private static readonly RunStartRequest Start =
        new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"], Session: null);

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(StackFixture.PostgresImage).Build();
    private readonly RedisContainer _redis = new RedisBuilder(StackFixture.RedisImage).Build();
    private readonly RedpandaContainer _redpanda = new RedpandaBuilder(StackFixture.RedpandaImage).Build();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() =>
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync(), StartBrokerAsync());

    private async Task StartBrokerAsync()
    {
        await _redpanda.StartAsync();
        await _redpanda.ExecAsync(["rpk", "cluster", "config", "set", "auto_create_topics_enabled", "false"]);   // as compose
    }

    public async ValueTask DisposeAsync()
    {
        await _postgres.DisposeAsync();
        await _redis.DisposeAsync();
        await _redpanda.DisposeAsync();
    }

    [Fact]
    public async Task KafkaDownDuringUploads_EveryJobIsPublishedOnceItIsBack()
    {
        var bootstrap = $"{_redpanda.Hostname}:{_redpanda.GetMappedPublicPort(9092)}";
        await using var factory = new ApiFactory(_postgres.GetConnectionString(), _redis.GetConnectionString() + ",abortConnect=false",
            bootstrap, "Development", new Dictionary<string, string?>
            {
                ["Outbox:BackoffCap"] = "00:00:02",   // so the drain after the outage is quick
                ["Monitors:Interval"] = "00:00:01",
            });
        var http = factory.CreateClient();
        await ReadyProbe.WaitUntilAsync(http, r => r.Status == "Healthy", TimeSpan.FromSeconds(60));

        await _redpanda.PauseAsync(Ct);
        var (downCode, _) = await ReadyProbe.WaitUntilAsync(http, r => r.StatusOf("kafka") == "Unhealthy");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, downCode);

        // Uploads during the outage: each start commits its genesis step and its job in one transaction.
        var runs = new List<string>();
        foreach (var player in new[] { "alice", "bob", "carol" })
        {
            var client = await ClientAsync(factory, player);
            runs.Add((await client.StartFencedRunAsync(Start, Ct)).RunId);
        }

        Assert.Equal(3L, await ScalarAsync(factory, "SELECT count(*) FROM run_steps WHERE status = 'Pending'"));
        await Task.Delay(TimeSpan.FromSeconds(12), Ct);   // longer than message.timeout.ms: the relay has tried and failed
        Assert.Equal(3L, await ScalarAsync(factory,
            "SELECT count(*) FROM outbox WHERE published_at IS NULL AND dead_lettered_at IS NULL AND topic = 'verify.steps'"));
        // Spec game-analytics: the facts of those starts wait in the outbox the same way, and drain with the jobs below.
        Assert.Equal(3L, await ScalarAsync(factory,
            "SELECT count(*) FROM outbox WHERE published_at IS NULL AND dead_lettered_at IS NULL AND topic = 'run.facts'"));
        Assert.True(await ScalarAsync(factory, "SELECT max(attempts)::bigint FROM outbox") >= 1, "the relay tried during the outage");

        await _redpanda.UnpauseAsync(Ct);
        await ReadyProbe.WaitUntilAsync(http, r => r.Status == "Healthy", TimeSpan.FromSeconds(60));
        await KafkaProbe.WaitUntilAsync(async () => await ScalarAsync(factory,
            "SELECT count(*) FROM outbox WHERE published_at IS NULL") == 0L, "the outbox to drain", TimeSpan.FromSeconds(60));

        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM outbox WHERE dead_lettered_at IS NOT NULL"));
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM outbox"));   // spec data-retention F7: it ends empty
        using var probe = KafkaProbe.For(factory);
        var messages = probe.Read(atLeast: 3);
        // At-least-once: a send that timed out on the client may still have reached the broker before the pause, so a row
        // can appear twice, always with its own message-id (the worker's step guard makes the repeat a duplicate).
        Assert.Equal(runs.Order(), messages.Select(m => m.Job!.RunId.ToString("D")).Distinct().Order());
        Assert.All(messages.GroupBy(m => m.Job!.RunId), g => Assert.Single(g.Select(m => m.MessageId).Distinct()));
    }
}
