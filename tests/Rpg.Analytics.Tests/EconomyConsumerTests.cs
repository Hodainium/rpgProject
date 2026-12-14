using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.Analytics.Tests;

/// <summary>
/// Spec analytics-economy 6.2 "Consumer wiring", with Redpanda in the path: facts on economy.facts and challenge.facts are projected
/// by their own groups (AE2); a poison economy fact parks into economy_parked_events and analytics.dlq (F3), and the redrive projects
/// it after a fix while the run consumer's parked rows go to the run projector (AE3); the parked gauge is the sum of the tables; the
/// lag gauge has both new topics (F6); a database that is down pauses the economy consumer without parking (F5).
/// </summary>
[Collection(StackCollection.Name)]
public sealed class EconomyConsumerTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<long> Count(AnalyticsFactory factory, string sql, params object[] values) =>
        ViewSnapshot.CountAsync(factory.Data, sql, values);

    [Fact]
    public async Task FactsOnBothTopics_AreProjectedByTheirOwnGroups()
    {
        await using var factory = await AnalyticsFactory.CreateAsync(stack, economyTopics: true);
        _ = factory.Services;
        await factory.MigrateAsync();
        var stream = new EconomyStream();
        var player = Guid.NewGuid();
        stream.Credit(player, 300);
        stream.Buy(player, "descent-pack", 1, 100);
        stream.Open(player, "descent-pack", [EconomyStream.Card("a"), EconomyStream.Card("b", dust: 5)]);
        stream.Session(player);
        stream.Completed(player, "slime_slayer", 1, 100);
        stream.Grant(player, "slime_slayer", 1, 100);
        await Topics.ProduceAsync(stack.KafkaBootstrap, factory.Prefix, stream.Facts);

        await Eventually.TrueAsync(async () => await Count(factory, "SELECT count(*) FROM processed_events") == 6,
            "six facts are projected (the session without a name keeps nothing, live-dashboard L17)");
        Assert.Equal(1, await Count(factory, "SELECT count(*) FROM challenge_completions"));
        Assert.Equal(2, await Count(factory, "SELECT count(*) FROM pack_cards"));
        Assert.Equal(["challenge.facts|1", "economy.facts|5"], await ViewSnapshot.RowsAsync(factory.Data,
            "SELECT concat_ws('|', topic, count(*)) FROM processed_events GROUP BY topic"));
        Assert.Equal($"{stream.Gems(player)}|{stream.Dust(player)}", (await ViewSnapshot.RowsAsync(factory.Data,
            "SELECT concat_ws('|', gems, dust) FROM wallet_balances")).Single());

        var monitor = factory.Services.GetRequiredService<AnalyticsMonitor>();
        Assert.Contains((AnalyticsConsumers.EconomyGroup, EconomyFactTopics.EconomyFacts), monitor.Watched);
        Assert.Contains((AnalyticsConsumers.ChallengesGroup, ChallengeFactTopics.ChallengeFacts), monitor.Watched);
        await Eventually.TrueAsync(() => Task.FromResult(monitor.Lag.GetValueOrDefault(EconomyFactTopics.EconomyFacts, -1) == 0
                                                         && monitor.Lag.GetValueOrDefault(ChallengeFactTopics.ChallengeFacts, -1) == 0),
            "both groups have committed their offsets");
    }

    /// <summary>F6: the lag gauge reads the new topics, each against its own group.</summary>
    [Fact]
    public async Task Monitor_ReadsLagOfTheNewTopics()
    {
        await using var factory = await AnalyticsFactory.CreateAsync(stack, settings: new Dictionary<string, string?>
        {
            ["Analytics:EconomyConsumerEnabled"] = "false",
            ["Analytics:ChallengesConsumerEnabled"] = "false",
        }, economyTopics: true);
        _ = factory.Services;
        var stream = new EconomyStream();
        var player = Guid.NewGuid();
        stream.Credit(player, 300);
        stream.Buy(player, "descent-pack", 1, 100);
        stream.Dusted(player, "a", "Common", 5);
        stream.Completed(player, "slime_slayer", 1, 100);
        stream.Completed(player, "slime_slayer", 2, 150);
        await Topics.ProduceAsync(stack.KafkaBootstrap, factory.Prefix, stream.Facts);

        var monitor = factory.Services.GetRequiredService<AnalyticsMonitor>();
        await Eventually.TrueAsync(() => Task.FromResult(monitor.Lag.GetValueOrDefault(EconomyFactTopics.EconomyFacts) == 3
                                                         && monitor.Lag.GetValueOrDefault(ChallengeFactTopics.ChallengeFacts) == 2
                                                         && monitor.Lag.GetValueOrDefault(FactTopics.RunFacts, -1) == 0),
            "the lag counts 3 economy facts and 2 completions; the run consumer has nothing to read");
    }

    /// <summary>
    /// F3, AE3: an economy fact of another schemaVersion parks at once, and one failing with a class-23 error after the attempts,
    /// into economy_parked_events and analytics.dlq; a run fact parks into parked_events. The gauge is the sum of the tables. The
    /// redrive, once the cause is gone, hands each table's rows to its own handler and leaves the unreadable one parked.
    /// </summary>
    [Fact]
    public async Task EconomyProjector_UnknownSchemaVersion_Parks_AndRedrive_HandlesEachTablesRowsWithItsOwnHandler()
    {
        await using var factory = await AnalyticsFactory.CreateAsync(stack, economyTopics: true);
        var economy = new EconomyStream();
        var player = Guid.NewGuid();
        var stubbornBuy = economy.Buy(player, "descent-pack", 1, 100);
        var v2 = economy.Credit(player, 5);
        v2 = v2 with { Envelope = (FactEnvelope<GemsCredited>)v2.Envelope with { SchemaVersion = 2 } };
        economy.Facts[^1] = v2;
        economy.Dusted(player, "a", "Common", 5);   // after the poison: still projected

        var runs = new FactStream();
        runs.Start(Guid.NewGuid(), ["warrior"]);
        var stubbornRun = runs.Facts[0];

        factory.EconomyProjector.FailureHook = m => m.MessageId == stubbornBuy.EventId ? new PostgresException("forced", "ERROR", "ERROR", "23505") : null;
        factory.Projector.FailureHook = m => m.MessageId == stubbornRun.EventId ? new PostgresException("forced", "ERROR", "ERROR", "23505") : null;
        long gauge = -1;
        using var listener = ParkedGauge(value => Interlocked.Exchange(ref gauge, value));
        _ = factory.Services;
        await Topics.ProduceAsync(stack.KafkaBootstrap, factory.Prefix, economy.Facts.Concat(runs.Facts));

        await Eventually.TrueAsync(async () => await Count(factory, "SELECT count(*) FROM economy_parked_events") == 2
                                               && await Count(factory, "SELECT count(*) FROM parked_events") == 1
                                               && await Count(factory, "SELECT count(*) FROM card_dusts") == 1,
            "two economy facts and one run fact are parked, each in its consumer's table, and the rest projected");
        Assert.Equal(["23505|3", "NotSupportedException|1"], await ViewSnapshot.RowsAsync(factory.Data,
            "SELECT concat_ws('|', CASE WHEN reason LIKE 'PostgresException%' THEN '23505' ELSE split_part(reason, ':', 1) END, attempts) FROM economy_parked_events"));
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM challenge_parked_events"));
        var dead = Topics.ReadAll(stack.KafkaBootstrap, factory.Prefix + FactTopics.AnalyticsDeadLetter, 3, TimeSpan.FromSeconds(20));
        Assert.Equal(3, dead.Count);
        await Eventually.TrueAsync(() =>
        {
            listener.RecordObservableInstruments();
            return Task.FromResult(Interlocked.Read(ref gauge) == 3);
        }, "the parked gauge is the sum of the three tables");

        // The cause is gone: one event first (looked up in each table), then the rest; each by its own handler.
        factory.EconomyProjector.FailureHook = null;
        factory.Projector.FailureHook = null;
        using var admin = factory.ClientWith(PlayerAuth.OpsAdminRole);
        Assert.Equal(new RedriveResponse(1, 2), await RedriveAsync(admin, stubbornRun.EventId));
        Assert.Equal(1, await Count(factory, "SELECT count(*) FROM runs"));
        Assert.Equal(new RedriveResponse(1, 1), await RedriveAsync(admin, null));
        Assert.Equal(1, await Count(factory, "SELECT count(*) FROM pack_buys"));
        Assert.Equal(1, await Count(factory, "SELECT count(*) FROM economy_parked_events WHERE reason LIKE 'NotSupportedException%' AND attempts = 2"));
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM parked_events"));
    }

    /// <summary>F5: the database down while economy facts arrive: the consumer pauses and holds, parks nothing, then projects them all.</summary>
    [Fact]
    public async Task EconomyConsumer_DatabaseDown_PausesAndResumes()
    {
        await using var factory = await AnalyticsFactory.CreateAsync(stack, economyTopics: true);
        var stream = new EconomyStream();
        for (var p = 0; p < 4; p++)
        {
            var player = Guid.NewGuid();
            stream.Credit(player, 500);
            for (var i = 0; i < 10; i++)
            {
                stream.Dusted(player, "card." + i, "Common", 5);
            }
        }

        var down = 1;
        var failures = 0;
        factory.EconomyProjector.FailureHook = _ =>
        {
            if (Volatile.Read(ref down) == 0)
            {
                return null;
            }

            Interlocked.Increment(ref failures);
            return new NpgsqlException("the database is down", new SocketException());
        };
        _ = factory.Services;
        await factory.MigrateAsync();
        await Topics.ProduceAsync(stack.KafkaBootstrap, factory.Prefix, stream.Facts);

        await Eventually.TrueAsync(() => Task.FromResult(factory.EconomyConsumer.Paused && Volatile.Read(ref failures) >= 3),
            "the economy consumer holds the batch and has retried it");
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM economy_parked_events"));
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM processed_events"));

        Volatile.Write(ref down, 0);
        await Eventually.TrueAsync(async () => await Count(factory, "SELECT count(*) FROM processed_events") == stream.Facts.Count,
            "every economy fact is projected once the database is back");
        await Eventually.TrueAsync(() => Task.FromResult(!factory.EconomyConsumer.Paused), "the economy consumer resumes");
        Assert.Equal(40, await Count(factory, "SELECT count(*) FROM card_dusts"));
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM economy_parked_events"));
    }

    private static async Task<RedriveResponse> RedriveAsync(HttpClient admin, Guid? eventId)
    {
        using var response = await admin.PostAsJsonAsync("/api/v1/analytics/admin/redrive", new RedriveRequest(eventId), RpgJson.Options, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<RedriveResponse>(RpgJson.Options, Ct))!;
    }

    private static MeterListener ParkedGauge(Action<long> onValue)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (i, l) =>
            {
                if (i.Meter.Name == AnalyticsMetrics.MeterName && i.Name == "rpg.analytics_parked_events")
                {
                    l.EnableMeasurementEvents(i);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => onValue(value));
        listener.Start();
        return listener;
    }
}
