using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Npgsql;
using Rpg.Hosting.Kafka;
using Rpg.Hosting.Migrations;

namespace Rpg.Hosting.Lake;

/// <summary>
/// Spec data-lake DL9: the one-shot restore behind <c>tools/analytics_rebuild.sh --from-lake</c> (Rpg.Analytics
/// <c>--restore-from-lake</c>). Every group of the service is restored first; only then are their offsets committed, so a restore
/// that stops has committed none. The service itself must not run meanwhile.
/// </summary>
public static class LakeRestoreCommand
{
    public const string Option = "--restore-from-lake";

    /// <summary>Restored, and every group's offsets handed over.</summary>
    public const int Restored = 0;

    /// <summary>Stopped on the way: the database holds a part and must be recreated before the next try.</summary>
    public const int Stopped = 1;

    /// <summary>Nothing was restored: the database is not empty (spec topic-ids L1), a setting is missing, or a dependency did not answer.</summary>
    public const int Refused = 2;

    /// <param name="seededTables">The tables that hold rows in a database nothing was consumed into (the migrations write them).</param>
    public static async Task<int> RunAsync(IReadOnlyList<ILakeRestore> groups, EmbeddedMigrationRunner migrations,
        IReadOnlyCollection<string> seededTables, LakeOptions lake, KafkaOptions kafka, TextWriter output, CancellationToken ct)
    {
        async Task<int> Say(int code, string what)
        {
            await output.WriteLineAsync($"lake restore: {what}");
            return code;
        }

        if (lake.AccessKey.Length == 0 || lake.SecretKey.Length == 0)
        {
            return await Say(Refused, "Lake:AccessKey and Lake:SecretKey are not set (LAKE_ACCESS_KEY and LAKE_SECRET_KEY in infra/.env)");
        }

        if (lake.RestoreBatchSize < 1)
        {
            return await Say(Refused, "Lake:RestoreBatchSize must be at least 1");
        }

        var started = false;
        try
        {
            foreach (var source in groups.Select(g => g.DataSource).Distinct())
            {
                if (await FirstFilledTableAsync(source, seededTables, ct) is { } filled)
                {
                    return await Say(Refused, $"refused: the database is not empty ({filled} has rows). A restore goes only into a fresh one");
                }
            }

            await migrations.EnsureMigratedAsync(ct);   // only now: a refusal leaves a database in use as it is (F6)
            using var store = new S3LakeStore(lake);
            using var admin = new AdminClientBuilder(KafkaClients.Admin(kafka)).Build();
            var reader = new LakeReader(store, lake);
            var lives = await reader.LivesAsync(ct);
            started = true;
            var restored = new List<LakeRestoredGroup>();
            foreach (var group in groups)
            {
                restored.Add(await group.RunAsync(reader, lives, admin, lake.RestoreBatchSize, ct));
            }

            await LakeHandover.CheckAsync(admin, [.. restored.SelectMany(g => g.Handover)]);
            foreach (var group in restored.Where(g => g.Handover.Count > 0))
            {
                // Refused by the broker while the group has members (F10).
                await admin.AlterConsumerGroupOffsetsAsync([new ConsumerGroupTopicPartitionOffsets(group.Group, [.. group.Handover])],
                    new AlterConsumerGroupOffsetsOptions { RequestTimeout = LakeKafka.Timeout });
            }

            foreach (var group in restored)
            {
                foreach (var topic in group.Topics)
                {
                    var results = string.Join(", ", topic.Results.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Value} {r.Key}"));
                    var offsets = string.Join(" ", group.Handover.Where(h => h.Topic == topic.Topic).Select(h => $"{h.Partition.Value}:{h.Offset.Value}"));
                    await output.WriteLineAsync($"{topic.Topic}: {topic.Facts} facts in {topic.Elapsed.TotalSeconds:F1} s ({results}), "
                        + $"{topic.Repeated} repeats in the lake dropped; {group.Group} goes on at {offsets}");
                }
            }

            return await Say(Restored, $"done, {restored.Sum(g => g.Topics.Sum(t => t.Facts))} facts");
        }
        catch (Exception e) when (!ct.IsCancellationRequested)   // the command's last resort: whatever it was, say what it leaves behind
        {
            return started
                ? await Say(Stopped, $"STOPPED: {e.GetType().Name}: {e.Message}. The database holds only a part: recreate it before the next try, and do not start the service on it")
                : await Say(Refused, $"could not start: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>The first table with a row, the migrations' own records and <paramref name="seeded"/> aside; null: nothing was consumed.</summary>
    private static async Task<string?> FirstFilledTableAsync(NpgsqlDataSource source, IReadOnlyCollection<string> seeded, CancellationToken ct)
    {
        var tables = new List<string>();
        await using (var list = source.CreateCommand("SELECT tablename FROM pg_tables WHERE schemaname = current_schema() ORDER BY tablename"))
        await using (var reader = await list.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                tables.Add(reader.GetString(0));
            }
        }

        foreach (var table in tables.Where(t => t != "schema_migrations" && !seeded.Contains(t)))
        {
            await using var any = source.CreateCommand($"SELECT EXISTS (SELECT 1 FROM {SqlName.Quoted(table)})");
            if (await any.ExecuteScalarAsync(ct) is true)
            {
                return table;
            }
        }

        return null;
    }
}
