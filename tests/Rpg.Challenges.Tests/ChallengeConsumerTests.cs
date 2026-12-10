using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Challenges.Tests.Infrastructure;
using Rpg.Contracts.Challenges;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;
using Testcontainers.PostgreSql;
using static Rpg.Challenges.Tests.Infrastructure.RunFacts;

namespace Rpg.Challenges.Tests;

/// <summary>
/// Spec challenges 2.2, 3.6 (slice 4j): the consumer group rpg-challenges on a real broker: killed after its commit (F2), poison
/// parked and redriven (F11), its database down (F9), its lag, and the topics it creates.
/// </summary>
[Collection(StackCollection.Name)]
public class ChallengeConsumerTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> ConsumerOn = new() { ["Challenges:ConsumerEnabled"] = "true" };

    private static readonly ChallengeEntry Slimes = new("slime_slayer", ChallengeTabs.Kills, ChallengeCycles.Once,
        new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime"]), [10, 50]);

    private static async Task<ChallengesFactory> ConsumingAsync(StackFixture stack, string? database = null)
    {
        var factory = await ChallengesFactory.CreateAsync(stack, ConsumerOn, database, topics: true);
        await factory.ReadyAsync([Slimes]);
        return factory;
    }

    /// <summary>
    /// F2 (acceptance 2): Challenges dies after its commit, before the offset commit: the batch comes again; every event is processed
    /// already, so no double count and no second ChallengeCompleted.
    /// </summary>
    [Fact]
    public async Task KilledAfterCommit_NoDoubleCompletion()
    {
        await using var factory = await ConsumingAsync(stack);
        var (player, run) = (Guid.NewGuid(), Guid.NewGuid());
        var kills = 0;
        factory.Handler.AfterCommitHook = () => Interlocked.Increment(ref kills) == 1
            ? throw new InvalidOperationException("killed after the commit")
            : Task.CompletedTask;

        await ProduceAsync(factory.KafkaBootstrap, factory.Prefix,
            [Kills(player, run, 1, [("enemy.slime", 30)]), Kills(player, run, 2, [("enemy.slime", 25)])]);

        await Eventually.TrueAsync(async () => Volatile.Read(ref kills) >= 2
                                               && await factory.CountAsync("SELECT count(*) FROM challenge_processed_events") == 2,
            "the batch read again");
        Assert.Equal(55, await factory.ProgressAsync(player, Slimes.Id));
        Assert.Equal(2, (await factory.OutboxAsync()).Count);   // tiers 1 and 2, once each
        Assert.Equal(0, await factory.CountAsync("SELECT count(*) FROM challenge_parked_events"));
    }

    /// <summary>
    /// F11: a poison message (bad JSON, an unknown schema version) is parked (its row; the dead-letter copy is best effort) and the
    /// partition moves on; ops-admin's redrive (202) handles a row once its cause is gone; a player may not redrive.
    /// </summary>
    [Fact]
    public async Task Poison_IsParked_AndRedriveCounts()
    {
        await using var factory = await ConsumingAsync(stack);
        var player = Guid.NewGuid();
        // A fact the database cannot take yet (a counter the table refuses): a server-side failure, parked after the attempts.
        await factory.ExecuteAsync("ALTER TABLE challenge_progress ADD CONSTRAINT test_no_big CHECK (value < 1000)");
        var blocked = Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 5000)]);
        var unreadable = Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 1)]) with { Value = "{not json"u8.ToArray() };
        var v2 = Message(FactTypes.ActionVerified, player, Guid.NewGuid(), new { seq = 1 }, schemaVersion: 2);

        await ProduceAsync(factory.KafkaBootstrap, factory.Prefix, [blocked, unreadable, v2, Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 12)])]);

        await Eventually.TrueAsync(async () => await factory.CountAsync("SELECT count(*) FROM challenge_parked_events") == 3
                                               && await factory.ProgressAsync(player, Slimes.Id) == 12,
            "three parked and the fact after them counted");

        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue("not-ops-" + Guid.NewGuid()).AccessToken);
        using (var refused = await http.PostAsJsonAsync("/api/v1/admin/challenges/redrive", new ChallengeRedriveRequest(), RpgJson.Options, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        await factory.ExecuteAsync("ALTER TABLE challenge_progress DROP CONSTRAINT test_no_big");
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue("ops-" + Guid.NewGuid(), [PlayerAuth.OpsAdminRole]).AccessToken);
        using var done = await http.PostAsJsonAsync("/api/v1/admin/challenges/redrive", new ChallengeRedriveRequest(), RpgJson.Options, Ct);

        Assert.Equal(HttpStatusCode.Accepted, done.StatusCode);
        var result = (await done.Content.ReadFromJsonAsync<ChallengeRedriveResponse>(RpgJson.Options, Ct))!;
        Assert.Equal((1, 2), (result.Rows, result.StillParked));   // the blocked fact counted; the unreadable two stay parked
        Assert.Equal(5012, await factory.ProgressAsync(player, Slimes.Id));
    }

    /// <summary>F9: the Challenges database down: the consumer pauses and retries, never parks; readiness and the read say so; then it catches up.</summary>
    [Fact]
    public async Task DatabaseDown_IsNeverParked()
    {
        await using var postgres = new PostgreSqlBuilder(StackFixture.PostgresImage).Build();
        await postgres.StartAsync(Ct);
        var connection = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString()) { Timeout = 3, CommandTimeout = 3 }.ConnectionString;
        await using var factory = await ConsumingAsync(stack, connection);
        var player = Guid.NewGuid();
        await ProduceAsync(factory.KafkaBootstrap, factory.Prefix, [Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 3)])]);
        await Eventually.TrueAsync(async () => await factory.ProgressAsync(player, Slimes.Id) == 3, "the first fact");

        await postgres.PauseAsync(Ct);
        await ProduceAsync(factory.KafkaBootstrap, factory.Prefix,
            [Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 4)]), Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 5)])]);
        await Eventually.TrueAsync(() => Task.FromResult(factory.Consumer.Paused), "the consumer pauses", TimeSpan.FromSeconds(60));
        using (var client = factory.CreateClient())
        {
            using var ready = await client.GetAsync("/health/ready", Ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue("down-" + Guid.NewGuid()).AccessToken);
            using var read = await client.GetAsync("/api/v1/challenges", Ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, read.StatusCode);
            Assert.Contains("\"errorCode\":1501", await read.Content.ReadAsStringAsync(Ct));
        }

        await postgres.UnpauseAsync(Ct);
        await Eventually.TrueAsync(async () => await factory.ProgressAsync(player, Slimes.Id) == 12, "caught up", TimeSpan.FromSeconds(90));
        Assert.Equal(0, await factory.CountAsync("SELECT count(*) FROM challenge_parked_events"));
    }

    /// <summary>3.6, 5: rpg_challenge_consumer_lag counts what the group has not read; Challenges creates challenge.facts and challenges.dlq.</summary>
    [Fact]
    public async Task TheMonitor_ReadsTheLag_AndTheTopicsAreCreated()
    {
        await using var factory = await ChallengesFactory.CreateAsync(stack,
            new Dictionary<string, string?> { ["Challenges:MonitorInterval"] = "00:00:00.200" }, topics: true);
        await factory.MigrateAsync();
        var monitor = factory.Services.GetRequiredService<ChallengeMonitor>();
        await ProduceAsync(factory.KafkaBootstrap, factory.Prefix,
            [Kills(Guid.NewGuid(), Guid.NewGuid(), 1, [("a", 1)]), Kills(Guid.NewGuid(), Guid.NewGuid(), 1, [("b", 1)])]);

        await Eventually.TrueAsync(() => Task.FromResult(monitor.Lag.GetValueOrDefault(ChallengeConsumers.Group) == 2),
            "the lag of the stopped consumer is read");
        using var admin = new Confluent.Kafka.AdminClientBuilder(new Confluent.Kafka.AdminClientConfig { BootstrapServers = factory.KafkaBootstrap })
            .Build();
        foreach (var topic in new[] { ChallengeFactTopics.ChallengeFacts, ChallengeConsumers.DeadLetter }.Select(t => factory.Prefix + t))
        {
            await Eventually.TrueAsync(() => Task.FromResult(admin.GetMetadata(topic, TimeSpan.FromSeconds(3)).Topics
                .Any(t => t.Topic == topic && t.Error.Code == Confluent.Kafka.ErrorCode.NoError)), $"{topic} exists");
        }
    }
}
