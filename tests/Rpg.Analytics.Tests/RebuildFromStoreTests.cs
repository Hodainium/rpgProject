using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Contracts.Facts;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Tests.Tiered;

namespace Rpg.Analytics.Tests;

/// <summary>
/// Spec tiered-storage 6.3, the proof the slice rests on: Analytics' database is thrown away and built again by a plain replay, of
/// facts the broker no longer has on its disk.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class RebuildFromStoreTests(StackFixture stack, TieredKafka kafka) : IClassFixture<TieredKafka>
{
    private static readonly string[] Names =
        [FactTopics.RunActions, FactTopics.RunFacts, FactTopics.RunVerified, EconomyFactTopics.EconomyFacts, ChallengeFactTopics.ChallengeFacts];
    private static readonly string[] Groups = ["rpg-analytics", "rpg-analytics-economy", "rpg-analytics-challenges"];

    [Fact]
    public async Task Analytics_RebuiltFromFactsOnlyInTheStore_IsTheSame()
    {
        const string prefix = "rebuild.";
        var golden = GoldenStreamTests.Load();
        var now = GoldenStreamTests.CapturedAt(golden);
        var others = OtherFacts(now);
        var facts = golden.Count + others.Count;
        await Topics.EnsureAsync(kafka.Bootstrap, prefix, economy: true, localRetention: TimeSpan.FromSeconds(1));
        Dictionary<string, List<string>> expected;
        await using (var live = new AnalyticsFactory(await stack.NewDatabaseAsync(), kafka.Bootstrap, prefix, redis: stack.RedisConnectionString))
        {
            _ = live.Services;
            using (var producer = new ProducerBuilder<byte[], byte[]>(KafkaClients.Producer(Topics.Options(kafka.Bootstrap, prefix), "test-relay")).Build())
            {
                foreach (var message in golden)
                {
                    await Topics.ProduceAsync(producer, prefix, message.Name, message.Key!, message.Value, message.Headers);
                }
            }

            await Topics.ProduceAsync(kafka.Bootstrap, prefix, others);
            await ReadToTheEndAsync(prefix, facts);
            expected = await SnapshotAsync(live, now);
        }

        await kafka.WaitUntilOnlyInStoreAsync(@"rebuild\.(" + string.Join('|', Names.Select(n => n.Replace(".", @"\.", StringComparison.Ordinal))) + ")");

        // As tools/analytics_rebuild.sh: a new database, and no group left.
        using (var admin = Admin())
        {
            await admin.DeleteGroupsAsync([.. Groups.Select(g => prefix + g)]);
        }

        await using var rebuilt = new AnalyticsFactory(await stack.NewDatabaseAsync(), kafka.Bootstrap, prefix, redis: stack.RedisConnectionString);
        _ = rebuilt.Services;
        await ReadToTheEndAsync(prefix, facts);

        ViewSnapshot.Equal(expected, await SnapshotAsync(rebuilt, now));
        // Every fact once. Analytics reads ActionVerified and keeps nothing of it, not even a receipt (spec game-analytics G8).
        var kept = golden.Select(m => m.Type).Concat(others.Select(f => f.Type)).Count(t => t != FactTypes.ActionVerified);
        Assert.Equal(kept, await ViewSnapshot.CountAsync(rebuilt.Data, "SELECT count(*) FROM processed_events"));
    }

    /// <summary>Two more players' runs and three players' economy and challenge facts, at the golden stream's time.</summary>
    internal static List<StreamFact> OtherFacts(DateTimeOffset now)
    {
        var start = now.AddHours(-2);
        var economy = new EconomyStream(start);
        for (var i = 0; i < 3; i++)
        {
            var player = new Guid(i + 1, 0, 0, new byte[8]);
            economy.Session(player, name: $"Player \"{i}\" é");
            economy.Credit(player, 500);
            economy.Buy(player, "descent-pack", 2, 100);
            economy.Open(player, "descent-pack", [EconomyStream.Card("a"), EconomyStream.Card("b", "Rare", dust: 20)]);
            economy.Dusted(player, "a", "Common", 5);
            economy.Crafted(player, "c", "Common", 10);
            for (var tier = 1; tier <= 4; tier++)
            {
                economy.Completed(player, "slime_slayer", tier, 100, tierCount: 4);
                economy.Grant(player, "slime_slayer", tier, 100);
            }
        }

        return [.. Scenario.Build(new Guid(8, 0, 0, new byte[8]), start).Stream.Facts, .. Scenario.Build(new Guid(9, 0, 0, new byte[8]), start).Stream.Facts,
            .. economy.Facts];
    }

    internal static async Task<Dictionary<string, List<string>>> SnapshotAsync(AnalyticsFactory factory, DateTimeOffset now)
    {
        Assert.True(await factory.RefreshAsync());
        var snapshot = await ViewSnapshot.TakeAsync(factory.Data, liveNow: now, economy: true);
        // Every projection too, with what a replay does not repeat (when a row was written) left out.
        foreach (var table in await ViewSnapshot.RowsAsync(factory.Data,
            "SELECT tablename FROM pg_tables WHERE schemaname = 'public' AND tablename NOT IN ('schema_migrations', 'view_refreshes')"))
        {
            snapshot["table " + table] = await ViewSnapshot.RowsAsync(factory.Data,
                $"SELECT (to_jsonb(t) - 'processed_at' - 'updated_at' - 'parked_at')::text FROM {table} t");
        }

        return snapshot;
    }

    private async Task ReadToTheEndAsync(string prefix, int facts) => await Eventually.TrueAsync(async () =>
    {
        using var admin = Admin();
        long read = 0;
        foreach (var group in Groups)
        {
            var committed = await admin.ListConsumerGroupOffsetsAsync([new ConsumerGroupTopicPartitions(prefix + group, null)]);
            read += committed.Single().Partitions.Sum(p => Math.Max(0, p.Offset.Value));
        }

        return read == facts;
    }, "every group is at the end of its topics");

    private IAdminClient Admin() => new AdminClientBuilder(new AdminClientConfig { BootstrapServers = kafka.Bootstrap }).Build();
}
