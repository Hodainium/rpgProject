using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Contracts.Facts;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.Analytics.Tests;

/// <summary>
/// Spec tiered-storage 10.2, the claim that lets tools/analytics_rebuild.sh put an old database back: with its groups at the topics'
/// start again it applies nothing twice, although retention deleted its receipts, and takes the facts it missed.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class PutBackTests(StackFixture stack)
{
    private static readonly string[] Groups = ["rpg-analytics", "rpg-analytics-economy", "rpg-analytics-challenges"];

    [Fact]
    public async Task OldDatabase_ReadFromTheStart_ChangesNothing_AndTakesWhatItMissed()
    {
        var prefix = $"back{Guid.NewGuid():N}.";
        var start = DateTimeOffset.UtcNow.AddHours(-2);
        var (before, missed) = (Facts(1, start), Facts(2, start.AddMinutes(30)));
        await Topics.EnsureAsync(stack.KafkaBootstrap, prefix, economy: true);
        await Topics.ProduceAsync(stack.KafkaBootstrap, prefix, before);

        var database = await stack.NewDatabaseAsync();
        Dictionary<string, List<string>> old;
        await using (var first = new AnalyticsFactory(database, stack.KafkaBootstrap, prefix, redis: stack.RedisConnectionString))
        {
            _ = first.Services;
            await ReadToTheEndAsync(prefix, before.Count);
            old = await RowsAsync(first);
            // As retention does after a week: from here only the watermark knows what was applied.
            await ViewSnapshot.RowsAsync(first.Data, "DELETE FROM processed_events RETURNING 1");
        }

        // A rebuild ran meanwhile: new facts, which only the new database saw. Then the old one is back, its groups at the start.
        await Topics.ProduceAsync(stack.KafkaBootstrap, prefix, missed);
        using (var admin = Admin())
        {
            await admin.DeleteGroupsAsync([.. Groups.Select(g => prefix + g)]);
        }

        await using var back = new AnalyticsFactory(database, stack.KafkaBootstrap, prefix, redis: stack.RedisConnectionString);
        _ = back.Services;
        await ReadToTheEndAsync(prefix, before.Count + missed.Count);

        var now = await RowsAsync(back);
        foreach (var (table, rows) in old.Where(t => t.Key != "known_characters"))   // the same characters in every scenario
        {
            var ids = missed.Select(f => f.PlayerId.ToString()).Concat(missed.Select(f => f.RunId.ToString())).Where(id => id != Guid.Empty.ToString()).ToHashSet();
            var kept = now[table].Where(r => !ids.Any(r.Contains)).ToList();
            if (table is "pack_cards")   // named by its opening only
            {
                Assert.Equal(rows.Count * 2, now[table].Count);
                Assert.Empty(rows.Except(now[table]));
                continue;
            }

            Assert.True(rows.SequenceEqual(kept), $"{table}: the old rows changed");
            Assert.True(rows.Count == 0 || now[table].Count > rows.Count, $"{table}: nothing of what it missed");
        }

        // Nothing old was even applied again: a receipt is written for every fact that is.
        Assert.Equal(missed.Count(f => f.Type != FactTypes.ActionVerified), await ViewSnapshot.CountAsync(back.Data, "SELECT count(*) FROM processed_events"));
    }

    private static List<StreamFact> Facts(int seed, DateTimeOffset start)
    {
        var player = new Guid(seed, 0, 0, new byte[8]);
        var economy = new EconomyStream(start);
        economy.Session(player, name: $"Player {seed}");
        economy.Credit(player, 500);
        economy.Buy(player, "descent-pack", 2, 100);
        economy.Open(player, "descent-pack", [EconomyStream.Card("a"), EconomyStream.Card("b", "Rare", dust: 20)]);
        economy.Completed(player, "slime_slayer", 1, 100, tierCount: 4);
        return [.. Scenario.Build(new Guid(seed + 100, 0, 0, new byte[8]), start).Stream.Facts, .. economy.Facts];
    }

    private static async Task<Dictionary<string, List<string>>> RowsAsync(AnalyticsFactory factory)
    {
        var tables = new Dictionary<string, List<string>>();
        foreach (var table in await ViewSnapshot.RowsAsync(factory.Data,
            "SELECT tablename FROM pg_tables WHERE schemaname = 'public' AND tablename NOT IN ('schema_migrations', 'view_refreshes', 'processed_events', 'consumer_offsets')"))
        {
            tables[table] = await ViewSnapshot.RowsAsync(factory.Data, $"SELECT to_jsonb(t)::text FROM {table} t");
        }

        return tables;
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

    private IAdminClient Admin() => new AdminClientBuilder(new AdminClientConfig { BootstrapServers = stack.KafkaBootstrap }).Build();
}
