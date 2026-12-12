using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;
using Testcontainers.PostgreSql;

namespace Rpg.Analytics.Tests;

/// <summary>
/// Spec game-analytics 6.3 with Kafka in the path: the consumer group reads from the earliest offset, a rebuild and a
/// redelivery give identical views (F1, F2, target architecture 10), poison parks and the partition moves on (F5) with its
/// redrive, a database that is down pauses without parking (F7), batching (G8), a rebalance while a batch is held, the
/// refresher's lock (G20, F16) and the lag gauge (F18).
/// </summary>
[Collection(StackCollection.Name)]
public sealed class ConsumerTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<long> Count(AnalyticsFactory factory, string sql, params object[] values) =>
        ViewSnapshot.CountAsync(factory.Data, sql, values);

    private static async Task WaitProcessedAsync(AnalyticsFactory factory, long events, TimeSpan? timeout = null)
    {
        await factory.MigrateAsync();   // the startup migration runs in the background
        await Eventually.TrueAsync(async () => await Count(factory, "SELECT count(*) FROM processed_events") >= events,
            $"{events} events are processed", timeout);
    }

    private static int Projected(IEnumerable<StreamFact> facts) => facts.Count(f => f.Type != FactTypes.ActionVerified);

    /// <summary>
    /// G8 earliest, F2, rebuild: facts published before the group ever existed are all projected; a second group replaying
    /// the topics into the same database finds only duplicates; a fresh database rebuilt from offset 0 has identical views.
    /// </summary>
    [Fact]
    public async Task AGroupStartingLate_ReadsEverything_AndARebuildIsIdentical()
    {
        var prefix = $"a{Guid.NewGuid():N}.";
        await Topics.EnsureAsync(stack.KafkaBootstrap, prefix);
        var scenario = Scenario.Build();
        await Topics.ProduceAsync(stack.KafkaBootstrap, prefix, scenario.Stream.Facts);   // before any consumer exists
        var expectedEvents = Projected(scenario.Stream.Facts);

        await using var live = await AnalyticsFactory.CreateAsync(stack, prefix);
        _ = live.Services;
        await WaitProcessedAsync(live, expectedEvents);
        await live.RefreshAsync();
        var views = await ViewSnapshot.TakeAsync(live.Data);

        // The same views as projecting the stream directly (the consumer adds nothing and loses nothing).
        await using var direct = await AnalyticsFactory.CreateAsync(stack, settings: new Dictionary<string, string?> { ["Analytics:ConsumerEnabled"] = "false" });
        await direct.MigrateAsync();
        await direct.Projector.ProjectBatchAsync(scenario.Stream.Facts.Select((f, i) => f.Message(i)).ToList(), Ct);
        await direct.RefreshAsync();
        ViewSnapshot.Equal(views, await ViewSnapshot.TakeAsync(direct.Data));

        // F2 / F1: every message delivered again (a new group from offset 0) into the same database: all duplicates.
        await live.DisposeAsync();
        await using (var again = new AnalyticsFactory(live.Database, stack.KafkaBootstrap, prefix,
                         new Dictionary<string, string?> { ["Analytics:ConsumerGroup"] = "rpg-analytics-again" },
                         stack.RedisConnectionString))
        {
            var duplicates = 0L;
            using var listener = Listen("rpg.analytics_events", (value, tags) =>
            {
                if (Tag(tags, "result") == FactResults.Duplicate)
                {
                    Interlocked.Add(ref duplicates, value);
                }
            });
            _ = again.Services;
            await Eventually.TrueAsync(() => Task.FromResult(Interlocked.Read(ref duplicates) >= expectedEvents),
                "every redelivered message is a duplicate");
            await again.RefreshAsync();
            ViewSnapshot.Equal(views, await ViewSnapshot.TakeAsync(again.Data));
        }

        // Rebuild (2.5): a new database, the group reset to the start (here: a new group) gives identical views.
        await using var rebuilt = await AnalyticsFactory.CreateAsync(stack, prefix,
            new Dictionary<string, string?> { ["Analytics:ConsumerGroup"] = "rpg-analytics-rebuild" });
        _ = rebuilt.Services;
        await WaitProcessedAsync(rebuilt, expectedEvents);
        await rebuilt.RefreshAsync();
        ViewSnapshot.Equal(views, await ViewSnapshot.TakeAsync(rebuilt.Data));
    }

    /// <summary>
    /// F5, G8: a malformed message parks at once, a class-23 failure after three attempts; each gets a parked_events row and a
    /// copy on analytics.dlq with x-reason; the rest of the batch projects and the partition moves on. Redrive projects the
    /// one whose cause is gone and leaves the malformed one parked.
    /// </summary>
    [Fact]
    public async Task PoisonFacts_AreParked_ThePartitionMovesOn_AndRedriveProjectsWhatItCan()
    {
        await using var factory = await AnalyticsFactory.CreateAsync(stack);
        var stream = new FactStream();
        var run = stream.Start(Guid.NewGuid(), ["warrior"]);
        for (var i = 0; i < 20; i++)
        {
            run.Act("enter_room", 0, cell: i);
        }

        var stubborn = stream.Facts[10];   // fails with a constraint violation until the hook is cleared
        var attempts = 0;
        factory.Projector.FailureHook = message =>
        {
            if (message.MessageId != stubborn.EventId)
            {
                return null;
            }

            Interlocked.Increment(ref attempts);
            return new PostgresException("forced", "ERROR", "ERROR", "23505");
        };

        await Topics.ProduceAsync(stack.KafkaBootstrap, factory.Prefix, stream.Facts.Take(15));
        using (var producer = new ProducerBuilder<byte[], byte[]>(new ProducerConfig { BootstrapServers = stack.KafkaBootstrap }).Build())
        {
            var good = stream.Facts[15];
            await Topics.ProduceAsync(producer, factory.Prefix, good.Topic, Encoding.UTF8.GetBytes(run.Player.ToString("D")),
                "{not json"u8.ToArray(), good.Headers(DateTimeOffset.UtcNow).Where(h => h.Key != FactTopics.MessageIdHeader)
                    .Append(new(FactTopics.MessageIdHeader, Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("D")))));
        }

        await Topics.ProduceAsync(stack.KafkaBootstrap, factory.Prefix, stream.Facts.Skip(15));   // after the poison: still projected

        await Eventually.TrueAsync(async () => await Count(factory, "SELECT count(*) FROM parked_events") == 2
                                               && await Count(factory, "SELECT count(*) FROM actions") == 19,
            "both poison messages are parked and the other 19 actions projected");
        Assert.True(Volatile.Read(ref attempts) >= 3);   // its batch, then Analytics:MaxAttempts on its own
        Assert.Equal(["23505|3", "JsonException|1"], await ViewSnapshot.RowsAsync(factory.Data,
            "SELECT concat_ws('|', CASE WHEN reason LIKE 'PostgresException%' THEN '23505' ELSE split_part(reason, ':', 1) END, attempts) FROM parked_events"));
        var dead = Topics.ReadAll(stack.KafkaBootstrap, factory.Prefix + FactTopics.AnalyticsDeadLetter, 2, TimeSpan.FromSeconds(20));
        Assert.Equal(2, dead.Count);
        Assert.All(dead, d => Assert.True(d.Message.Headers.TryGetLastBytes(FactTopics.ReasonHeader, out _)));

        // The cause is gone: redrive projects it; the malformed one stays parked.
        factory.Projector.FailureHook = null;
        using var admin = factory.ClientWith(PlayerAuth.OpsAdminRole);
        using var response = await admin.PostAsJsonAsync("/api/v1/analytics/admin/redrive", new RedriveRequest(), RpgJson.Options, Ct);
        response.EnsureSuccessStatusCode();
        Assert.Equal(new RedriveResponse(1, 1), await response.Content.ReadFromJsonAsync<RedriveResponse>(RpgJson.Options, Ct));
        Assert.Equal(20, await Count(factory, "SELECT count(*) FROM actions"));
        Assert.Equal(2, await Count(factory, "SELECT attempts FROM parked_events"));   // the malformed one, tried again

        // The redrive needs ops-admin (G13).
        using var reader = factory.ClientWith(PlayerAuth.AnalyticsReaderRole);
        using var refused = await reader.PostAsJsonAsync("/api/v1/analytics/admin/redrive", new RedriveRequest(), RpgJson.Options, Ct);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, refused.StatusCode);
    }

    /// <summary>
    /// G8: a batch of many messages over several partitions commits once and commits every partition; a down failure
    /// mid-batch holds the batch and pauses, parks nothing, counts no attempt, and projects it all once the cause is gone.
    /// </summary>
    [Fact]
    public async Task ADownFailure_PausesAndHolds_ParksNothing_ThenProjectsEverything()
    {
        await using var factory = await AnalyticsFactory.CreateAsync(stack);
        var stream = new FactStream();
        for (var p = 0; p < 6; p++)
        {
            var run = stream.Start(Guid.NewGuid(), ["warrior"]);   // six players: several partitions
            for (var i = 0; i < 40; i++)
            {
                run.Act("enter_room", 0, cell: i);
            }
        }

        var down = 1;
        var failures = 0;
        factory.Projector.FailureHook = _ =>
        {
            if (Volatile.Read(ref down) == 1)
            {
                Interlocked.Increment(ref failures);
                return new NpgsqlException("the database is down", new SocketException());
            }

            return null;
        };
        long largest = 0;
        using var listener = Listen("rpg.analytics_batch_size", (value, _) =>
        {
            if (value > Interlocked.Read(ref largest))
            {
                Interlocked.Exchange(ref largest, value);
            }
        });
        _ = factory.Services;
        await Topics.ProduceAsync(stack.KafkaBootstrap, factory.Prefix, stream.Facts);

        await Eventually.TrueAsync(() => Task.FromResult(factory.Consumer.Paused && Volatile.Read(ref failures) >= 3),
            "the consumer holds the batch and has retried it");
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM parked_events"));
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM processed_events"));

        Volatile.Write(ref down, 0);
        await WaitProcessedAsync(factory, stream.Facts.Count);
        await Eventually.TrueAsync(() => Task.FromResult(!factory.Consumer.Paused), "the consumer resumes");
        Assert.Equal(240, await Count(factory, "SELECT count(*) FROM actions"));
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM parked_events"));
        Assert.True(Interlocked.Read(ref largest) > 50, $"batches gather many messages (largest {largest})");

        var monitor = factory.Services.GetRequiredService<AnalyticsMonitor>();
        // Five topics since spec analytics-economy (the economy and challenge topics are not created here: lag 0).
        await Eventually.TrueAsync(() => Task.FromResult(monitor.Lag.Count == 5 && monitor.Lag.Values.All(v => v == 0)),
            "every partition's offset is committed");
    }

    /// <summary>F7: the real analytics database paused (unreachable): nothing parked or skipped, readiness says so, then it catches up.</summary>
    [Fact]
    public async Task TheAnalyticsDatabaseDown_PausesWithoutParking_AndCatchesUp()
    {
        await using var postgres = new PostgreSqlBuilder(StackFixture.PostgresImage).Build();
        await postgres.StartAsync(Ct);
        var connection = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString()) { Timeout = 3, CommandTimeout = 3 }.ConnectionString;
        await using var factory = await AnalyticsFactory.CreateAsync(stack, database: connection);
        await factory.MigrateAsync();
        _ = factory.Services;

        var stream = new FactStream();
        var run = stream.Start(Guid.NewGuid(), ["warrior"]);
        await Topics.ProduceAsync(stack.KafkaBootstrap, factory.Prefix, stream.Facts);
        await WaitProcessedAsync(factory, 1);

        await postgres.PauseAsync(Ct);
        for (var i = 0; i < 10; i++)
        {
            run.Act("enter_room", 0, cell: i);
        }

        await Topics.ProduceAsync(stack.KafkaBootstrap, factory.Prefix, stream.Facts.Skip(1));
        await Eventually.TrueAsync(() => Task.FromResult(factory.Consumer.Paused), "the consumer pauses", TimeSpan.FromSeconds(60));
        using (var client = factory.CreateClient())
        using (var ready = await client.GetAsync("/health/ready", Ct))
        {
            Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        }

        await postgres.UnpauseAsync(Ct);
        await WaitProcessedAsync(factory, 11, TimeSpan.FromSeconds(90));
        Assert.Equal(10, await Count(factory, "SELECT count(*) FROM actions"));
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM parked_events"));
    }

    /// <summary>
    /// G8 rebalance: a member holding a batch (its database "down") loses partitions to a second member; the revoked messages
    /// leave its batch uncommitted, the new owner projects them, and once the first recovers every fact is projected once.
    /// </summary>
    [Fact]
    public async Task ARebalanceWhileABatchIsHeld_MovesThoseMessagesToTheNewOwner_EachProjectedOnce()
    {
        var prefix = $"a{Guid.NewGuid():N}.";
        var database = await stack.NewDatabaseAsync();
        await using var first = await AnalyticsFactory.CreateAsync(stack, prefix, database: database);
        var stream = new FactStream();
        for (var p = 0; p < 12; p++)
        {
            stream.Start(Guid.NewGuid(), ["warrior"]).Act("enter_room", 0, cell: 1).Act("enter_room", 0, cell: 2);
        }

        var down = 1;
        first.Projector.FailureHook = _ => Volatile.Read(ref down) == 1 ? new TimeoutException("down") : null;
        await Topics.ProduceAsync(stack.KafkaBootstrap, prefix, stream.Facts);
        await Eventually.TrueAsync(() => Task.FromResult(first.Consumer.Paused && first.Consumer.Assigned.Count == 9),
            "the first member holds a batch over all nine partitions");

        await using var second = new AnalyticsFactory(database, stack.KafkaBootstrap, prefix, redis: stack.RedisConnectionString);
        _ = second.Services;
        await Eventually.TrueAsync(() => Task.FromResult(second.Consumer.Assigned.Count > 0 && first.Consumer.Assigned.Count < 9),
            "the second member takes some partitions", TimeSpan.FromSeconds(90));
        var moved = second.Consumer.Assigned.Count;
        await Eventually.TrueAsync(async () => await Count(second, "SELECT count(*) FROM processed_events") > 0,
            "the new owner projects the moved partitions");

        Volatile.Write(ref down, 0);
        await WaitProcessedAsync(first, stream.Facts.Count);
        Assert.Equal(24, await Count(first, "SELECT count(*) FROM actions"));
        Assert.Equal(stream.Facts.Count, await Count(first, "SELECT count(*) FROM processed_events"));
        Assert.True(moved is > 0 and < 9);
    }

    /// <summary>G20, F16: one refresher among replicas; killing its connection lets the other take over.</summary>
    [Fact]
    public async Task OneReplicaRefreshes_AndAnotherTakesOver_WhenItsConnectionDies()
    {
        var database = await stack.NewDatabaseAsync();
        var off = new Dictionary<string, string?> { ["Analytics:ConsumerEnabled"] = "false" };
        await using var one = await AnalyticsFactory.CreateAsync(stack, settings: off, database: database);
        await using var two = await AnalyticsFactory.CreateAsync(stack, settings: off, database: database);
        await one.MigrateAsync();

        Assert.True(await one.RefreshAsync());
        Assert.False(await two.RefreshAsync());   // the lock is held on one's dedicated connection
        Assert.True(await one.RefreshAsync());

        await using (var kill = one.Data.CreateCommand(
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = $1 AND datname = current_database()"))
        {
            kill.Parameters.Add(new NpgsqlParameter { Value = ViewRefresher.ApplicationName });
            await kill.ExecuteNonQueryAsync(Ct);
        }

        await Eventually.TrueAsync(() => two.RefreshAsync(), "the second replica takes the lock");
        Assert.False(await one.RefreshAsync());   // its connection is gone: it finds out, and now waits for the second
    }

    /// <summary>F18: the lag gauge counts facts the group has not consumed.</summary>
    [Fact]
    public async Task TheLagGauge_CountsUnconsumedFacts()
    {
        await using var factory = await AnalyticsFactory.CreateAsync(stack,
            settings: new Dictionary<string, string?> { ["Analytics:ConsumerEnabled"] = "false" });
        _ = factory.Services;
        var stream = new FactStream();
        stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0).Act("enter_room", 0, cell: 1).Verify(2);
        await Topics.ProduceAsync(stack.KafkaBootstrap, factory.Prefix, stream.Facts);

        var monitor = factory.Services.GetRequiredService<AnalyticsMonitor>();
        await Eventually.TrueAsync(() => Task.FromResult(
                monitor.Lag.GetValueOrDefault(FactTopics.RunActions) == 2 && monitor.Lag.GetValueOrDefault(FactTopics.RunFacts) == 2
                && monitor.Lag.GetValueOrDefault(FactTopics.RunVerified) == 2),
            "the lag counts 2 actions, 2 run facts, 2 verified actions");
    }

    private static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == name)
            {
                return tag.Value as string;
            }
        }

        return null;
    }

    private static MeterListener Listen(string instrument, Action<long, ReadOnlySpan<KeyValuePair<string, object?>>> onLong)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (i, l) =>
            {
                if (i.Meter.Name == AnalyticsMetrics.MeterName && i.Name == instrument)
                {
                    l.EnableMeasurementEvents(i);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => onLong(value, tags));
        listener.Start();
        return listener;
    }
}
