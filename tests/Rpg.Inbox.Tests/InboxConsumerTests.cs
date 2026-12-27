using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Inbox.Tests.Infrastructure;
using Testcontainers.PostgreSql;
using static Rpg.Inbox.Tests.Infrastructure.EconomyFactsTopic;

namespace Rpg.Inbox.Tests;

/// <summary>
/// Spec player-inbox 2.1, 3.5 (slice 4e): the consumer group rpg-inbox-economy on a real broker: killed after its commit (F2),
/// poison parked and redriven (F12), its database down (F8), and its lag.
/// </summary>
[Collection(StackCollection.Name)]
public class InboxConsumerTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> ConsumerOn = new() { ["Inbox:ConsumerEnabled"] = "true" };

    private static async Task<InboxFactory> ConsumingAsync(StackFixture stack, string? database = null)
    {
        var factory = await InboxFactory.CreateAsync(stack, ConsumerOn, database, topics: true);
        await factory.MigrateAsync();
        return factory;
    }

    private static Task<long> CountAsync(InboxFactory factory, string sql) => factory.ScalarAsync<long>(sql);

    /// <summary>F2 (acceptance 2): the Inbox dies after its commit, before the offset commit: the batch comes again, nothing twice.</summary>
    [Fact]
    public async Task KilledAfterCommit_NothingTwice()
    {
        await using var factory = await ConsumingAsync(stack);
        var player = Guid.NewGuid();
        var kills = 0;
        factory.Handler.AfterCommitHook = () => Interlocked.Increment(ref kills) == 1
            ? throw new InvalidOperationException("killed after the commit")
            : Task.CompletedTask;

        await ProduceAsync(factory.KafkaBootstrap, factory.Prefix,
            [Mark(player, "b1", "boss.lich", 30), Mark(player, "b1", "boss.lich", 20, character: "cleric"), Gift(player, Guid.NewGuid(), 25)]);

        await Eventually.TrueAsync(async () => Volatile.Read(ref kills) >= 2
                                               && await CountAsync(factory, "SELECT count(*) FROM inbox_processed_events") == 3,
            "the batch read again");
        Assert.Equal(2L, await CountAsync(factory, "SELECT count(*) FROM inbox_prompts"));
        Assert.Equal(50L, await factory.ScalarAsync<long>("SELECT sum(gems) FROM inbox_prompts WHERE player_id = $1", player));
        Assert.Equal(1L, await CountAsync(factory, "SELECT count(*) FROM inbox_mail"));
        Assert.Equal(0L, await CountAsync(factory, "SELECT count(*) FROM inbox_parked_events"));
    }

    /// <summary>
    /// F12: a poison message is parked (its row; the dead-letter copy is best effort) and the partition moves on; ops-admin's redrive
    /// (202) handles it once its cause is gone, and a player may not redrive.
    /// </summary>
    [Fact]
    public async Task Poison_IsParked_AndRedriveApplies()
    {
        await using var factory = await ConsumingAsync(stack);
        var player = Guid.NewGuid();
        var giftId = Guid.NewGuid();
        // A gift whose mail the table cannot take yet (a title the column refuses): a server-side failure, parked after the attempts.
        await factory.ExecuteAsync("ALTER TABLE inbox_mail ADD CONSTRAINT test_no_blocked CHECK (title <> 'blocked')");
        var poison = Gift(player, giftId, 25, "blocked");
        var unreadable = Mark(player, "b9", "boss.lich", 5) with { Value = "{not json"u8.ToArray() };

        await ProduceAsync(factory.KafkaBootstrap, factory.Prefix, [poison, unreadable, Mark(player, "b1", "boss.lich", 30)]);

        await Eventually.TrueAsync(async () => await CountAsync(factory, "SELECT count(*) FROM inbox_parked_events") == 2
                                               && await CountAsync(factory, "SELECT count(*) FROM inbox_prompts") == 1,
            "both parked and the mark after them handled");

        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue("not-ops-" + Guid.NewGuid()).AccessToken);
        using (var refused = await http.PostAsJsonAsync("/api/v1/admin/inbox/redrive", new InboxRedriveRequest(), RpgJson.Options, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        await factory.ExecuteAsync("ALTER TABLE inbox_mail DROP CONSTRAINT test_no_blocked");
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue("ops-" + Guid.NewGuid(), [PlayerAuth.OpsAdminRole]).AccessToken);
        using var done = await http.PostAsJsonAsync("/api/v1/admin/inbox/redrive", new InboxRedriveRequest(), RpgJson.Options, Ct);

        Assert.Equal(HttpStatusCode.Accepted, done.StatusCode);
        var result = (await done.Content.ReadFromJsonAsync<InboxRedriveResponse>(RpgJson.Options, Ct))!;
        Assert.Equal((1, 1), (result.Rows, result.StillParked));   // the gift handled; the unreadable one stays parked
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_mail WHERE gift_id = $1", giftId));
    }

    /// <summary>F8: the Inbox database down: the consumer pauses and retries, never parks; readiness says so; then it catches up.</summary>
    [Fact]
    public async Task DatabaseDown_IsNeverParked()
    {
        await using var postgres = new PostgreSqlBuilder(StackFixture.PostgresImage).Build();
        await postgres.StartAsync(Ct);
        var connection = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString()) { Timeout = 3, CommandTimeout = 3 }.ConnectionString;
        await using var factory = await ConsumingAsync(stack, connection);
        var player = Guid.NewGuid();
        await ProduceAsync(factory.KafkaBootstrap, factory.Prefix, [Mark(player, "b1", "boss.lich", 30)]);
        await Eventually.TrueAsync(async () => await CountAsync(factory, "SELECT count(*) FROM inbox_prompts") == 1, "the first mark");

        await postgres.PauseAsync(Ct);
        await ProduceAsync(factory.KafkaBootstrap, factory.Prefix, [Mark(player, "b2", "boss.lich", 30), Gift(player, Guid.NewGuid(), 5)]);
        await Eventually.TrueAsync(() => Task.FromResult(factory.Consumer.Paused), "the consumer pauses", TimeSpan.FromSeconds(60));
        using (var client = factory.CreateClient())
        {
            using var ready = await client.GetAsync("/health/ready", Ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue("down-" + Guid.NewGuid()).AccessToken);
            using var summary = await client.GetAsync("/api/v1/inbox/summary", Ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, summary.StatusCode);   // 3.7: 503 1501, the game shows a plain "Inbox"
            Assert.Contains("\"errorCode\":1501", await summary.Content.ReadAsStringAsync(Ct));
        }

        await postgres.UnpauseAsync(Ct);
        await Eventually.TrueAsync(async () => await CountAsync(factory, "SELECT count(*) FROM inbox_processed_events") == 3,
            "caught up", TimeSpan.FromSeconds(90));
        Assert.Equal(0L, await CountAsync(factory, "SELECT count(*) FROM inbox_parked_events"));
    }

    /// <summary>3.5: rpg_inbox_consumer_lag{group} counts what the group has not read; the monitor makes inbox.dlq.</summary>
    [Fact]
    public async Task TheMonitor_ReadsTheLag_AndMakesTheDeadLetterTopic()
    {
        await using var factory = await InboxFactory.CreateAsync(stack,
            new Dictionary<string, string?> { ["Inbox:MonitorInterval"] = "00:00:00.200" }, topics: true);
        await factory.MigrateAsync();
        var monitor = factory.Services.GetRequiredService<InboxMonitor>();
        await ProduceAsync(factory.KafkaBootstrap, factory.Prefix, [Mark(Guid.NewGuid(), "b1", "a", 1), Mark(Guid.NewGuid(), "b2", "b", 1)]);

        await Eventually.TrueAsync(() => Task.FromResult(monitor.Lag.GetValueOrDefault(Rpg.Contracts.Facts.InboxConsumers.EconomyGroup) == 2),
            "the lag of the stopped consumer is read");
        using var admin = new Confluent.Kafka.AdminClientBuilder(new Confluent.Kafka.AdminClientConfig { BootstrapServers = factory.KafkaBootstrap })
            .Build();
        var dlq = factory.Prefix + Rpg.Contracts.Facts.InboxConsumers.DeadLetter;
        await Eventually.TrueAsync(() => Task.FromResult(admin.GetMetadata(dlq, TimeSpan.FromSeconds(3)).Topics
            .Any(t => t.Topic == dlq && t.Error.Code == Confluent.Kafka.ErrorCode.NoError)), "inbox.dlq exists");
    }
}
