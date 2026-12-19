using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Contracts.Facts;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Lake;

namespace Rpg.Analytics.Tests;

/// <summary>The lake's object store, as compose runs it, with an empty bucket. The tests write the files themselves, in the sink's format.</summary>
public sealed class LakeStoreFixture : IAsyncLifetime
{
    private const string AccessKey = "lake-test";
    private const string SecretKey = "lake-test-secret";

    private IContainer? _store;

    public LakeOptions Options => new()
    {
        ServiceUrl = $"http://{_store!.Hostname}:{_store.GetMappedPublicPort(8333)}", AccessKey = AccessKey, SecretKey = SecretKey,
    };

    public async ValueTask InitializeAsync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Rpg.slnx")))
        {
            root = root.Parent;
        }

        var image = Regex.Match(File.ReadAllText(Path.Combine(root!.FullName, "infra", "docker-compose.yml")), @"image: (chrislusf/seaweedfs:\S+)").Groups[1].Value;
        _store = new ContainerBuilder(image)
            .WithCommand("server", "-s3", "-dir=/data", "-ip.bind=0.0.0.0", "-volume.max=0", "-master.volumeSizeLimitMB=1024")
            .WithEnvironment("AWS_ACCESS_KEY_ID", AccessKey).WithEnvironment("AWS_SECRET_ACCESS_KEY", SecretKey)
            .WithPortBinding(8333, true).Build();
        await _store.StartAsync();
        using var client = Client();
        for (var tries = 0; ; tries++)
        {
            try
            {
                await client.PutBucketAsync(Options.Bucket);
                return;
            }
            catch (Exception) when (tries < 60)   // still starting
            {
                await Task.Delay(500);
            }
        }
    }

    public ValueTask DisposeAsync() => _store?.DisposeAsync() ?? ValueTask.CompletedTask;

    /// <summary>One flush of the sink: the values, keys and headers of <paramref name="records"/> (contiguous offsets of one partition).</summary>
    public async Task FlushAsync(IReadOnlyList<ConsumeResult<byte[], byte[]>> records)
    {
        var first = records[0];
        var stem = $"facts/{first.Topic}/date={first.Message.Timestamp.UtcDateTime:yyyy-MM-dd}/{first.Topic}+{first.Partition.Value}+{first.Offset.Value:D10}";
        await PutAsync(stem + ".jsonl.gz", records.Select(r => Encoding.UTF8.GetString(r.Message.Value)));
        await PutAsync(stem + ".keys.json.gz", records.Select(r => JsonSerializer.Serialize(Encoding.UTF8.GetString(r.Message.Key))));
        await PutAsync(stem + ".headers.json.gz", records.Select(r => JsonSerializer.Serialize(new
        {
            headers = r.Message.Headers.Select(h => new { key = h.Key, value = Encoding.UTF8.GetString(h.GetValueBytes()) }),
        })));
    }

    private async Task PutAsync(string name, IEnumerable<string> lines)
    {
        using var zipped = new MemoryStream();
        using (var gzip = new GZipStream(zipped, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n"))));
        }

        zipped.Position = 0;
        using var client = Client();
        await client.PutObjectAsync(new PutObjectRequest { BucketName = Options.Bucket, Key = name, InputStream = zipped, UseChunkEncoding = false });
    }

    private AmazonS3Client Client() => new(new BasicAWSCredentials(Options.AccessKey, Options.SecretKey),
        new AmazonS3Config { ServiceURL = Options.ServiceUrl, AuthenticationRegion = Options.Region, ForcePathStyle = true });
}

/// <summary>Spec data-lake 6.3: Analytics' database rebuilt from the lake, then from what Kafka still has.</summary>
[Collection(StackCollection.Name)]
public sealed class LakeRestoreTests(StackFixture stack, LakeStoreFixture lake) : IClassFixture<LakeStoreFixture>
{
    private static readonly string[] Names = [.. LakeSink.Topics];
    private static readonly string[] Groups = ["rpg-analytics", "rpg-analytics-economy", "rpg-analytics-challenges"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The proof the retention rests on (DL13): a database restored from the lake's part of the history, whose topics have lost
    /// their beginning, and then fed by Kafka's rest, equals the one that consumed everything from Kafka.
    /// </summary>
    [Fact]
    public async Task RestoreFromLake_PlusTheTopicsTail_EqualsTheFullReplay()
    {
        var golden = GoldenStreamTests.Load();
        var now = GoldenStreamTests.CapturedAt(golden);
        var (facts, expected, prefix) = (0, new Dictionary<string, List<string>>(), "");
        await using (var full = await AnalyticsFactory.CreateAsync(stack, economyTopics: true))
        {
            prefix = full.Prefix;
            _ = full.Services;
            await ProduceAsync(prefix, golden, OtherFacts(now));
            facts = golden.Count + OtherFacts(now).Count;
            await WaitForLagZeroAsync(prefix, facts);
            expected = await SnapshotAsync(full, now);
        }

        var records = ReadTopics(prefix, facts);
        var halves = records.GroupBy(r => r.TopicPartition).ToDictionary(g => g.Key, g => g.Count() / 2);
        await FillLakeAsync(records, share: 2.0 / 3);
        using (var admin = Admin())
        {
            await admin.DeleteRecordsAsync(halves.Where(h => h.Value > 0).Select(h => new TopicPartitionOffset(h.Key, h.Value)));
        }

        var database = await stack.NewDatabaseAsync();
        var (exit, output) = await RestoreAsync(prefix, database);
        Assert.True(exit == LakeRestoreCommand.Restored, output);

        await using var rebuilt = await AnalyticsFactory.CreateAsync(stack, prefix, database: database, kafkaTopics: false);
        Assert.True(await ViewSnapshot.CountAsync(rebuilt.Data, "SELECT count(*) FROM processed_events") > 0);
        await WaitForLagZeroAsync(prefix, facts);
        ViewSnapshot.Equal(expected, await SnapshotAsync(rebuilt, now));
        Assert.Equal(0, await ViewSnapshot.CountAsync(rebuilt.Data,
            "SELECT (SELECT count(*) FROM parked_events) + (SELECT count(*) FROM economy_parked_events) + (SELECT count(*) FROM challenge_parked_events)"));
    }

    [Fact]
    public async Task Restore_SetsEachGroupsOffset_ToTheLakesEndPlusOne()
    {
        var (prefix, records) = await ProducedAsync();
        await FillLakeAsync(records, share: 0.5);

        var (exit, output) = await RestoreAsync(prefix, await stack.NewDatabaseAsync());

        Assert.True(exit == LakeRestoreCommand.Restored, output);
        var committed = await CommittedAsync(prefix);
        foreach (var name in Names)
        {
            for (var p = 0; p < 3; p++)
            {
                var written = records.Count(r => r.Topic == prefix + name && r.Partition.Value == p);
                Assert.Equal((long)Math.Ceiling(written * 0.5), committed[new TopicPartition(prefix + name, p)]);
            }
        }
    }

    [Fact]
    public async Task Restore_StampsTheLiveTopicId()
    {
        var (prefix, records) = await ProducedAsync();
        await FillLakeAsync(records, share: 1);
        var database = await stack.NewDatabaseAsync();

        var (exit, output) = await RestoreAsync(prefix, database);

        Assert.True(exit == LakeRestoreCommand.Restored, output);
        using var ids = new KafkaFactTopicIds(Topics.Options(stack.KafkaBootstrap, prefix));
        var live = await ids.DescribeAsync([.. Names.Select(n => prefix + n)], TimeSpan.FromSeconds(10), Ct);
        await using var data = Npgsql.NpgsqlDataSource.Create(database);
        Assert.Equal(
            records.GroupBy(r => r.TopicPartition).Select(g => $"{g.Key.Topic}|{g.Key.Partition.Value}|{g.Max(r => r.Offset.Value)}|{live[g.Key.Topic]}")
                .Order(StringComparer.Ordinal),
            await ViewSnapshot.RowsAsync(data, "SELECT concat_ws('|', topic, partition, applied_offset, topic_id) FROM consumer_offsets"));
    }

    /// <summary>F6: spec topic-ids L1.</summary>
    [Fact]
    public async Task Restore_IntoANonEmptyDatabase_IsRefused()
    {
        var (prefix, records) = await ProducedAsync();
        await FillLakeAsync(records, share: 1);
        var database = await stack.NewDatabaseAsync();
        await using var data = Npgsql.NpgsqlDataSource.Create(database);
        Assert.Equal(LakeRestoreCommand.Restored, (await RestoreAsync(prefix, database)).Exit);
        // As after Retention:ProcessedKeep: the receipts are gone, the projections are not.
        await ViewSnapshot.RowsAsync(data, "WITH gone AS (DELETE FROM processed_events RETURNING 1) SELECT count(*) FROM gone");
        await ViewSnapshot.RowsAsync(data, "WITH gone AS (DELETE FROM consumer_offsets RETURNING 1) SELECT count(*) FROM gone");
        var actions = await ViewSnapshot.CountAsync(data, "SELECT count(*) FROM actions");

        var (exit, output) = await RestoreAsync(prefix, database);

        Assert.Equal(LakeRestoreCommand.Refused, exit);
        Assert.Contains("not empty", output, StringComparison.Ordinal);
        Assert.Equal(actions, await ViewSnapshot.CountAsync(data, "SELECT count(*) FROM actions"));
        Assert.Equal(0, await ViewSnapshot.CountAsync(data, "SELECT count(*) FROM processed_events"));
    }

    /// <summary>F6: refused before the migrations too: the database may be an older service's, in use.</summary>
    [Fact]
    public async Task Restore_IntoAnOlderDatabaseInUse_DoesNotMigrateIt()
    {
        var database = await stack.NewDatabaseAsync();
        await using var data = Npgsql.NpgsqlDataSource.Create(database);
        await using (var create = data.CreateCommand("CREATE TABLE runs (run_id int); INSERT INTO runs VALUES (1)"))
        {
            await create.ExecuteNonQueryAsync(Ct);
        }

        var (exit, output) = await RestoreAsync($"a{Guid.NewGuid():N}.", database);

        Assert.Equal(LakeRestoreCommand.Refused, exit);
        Assert.Contains("runs has rows", output, StringComparison.Ordinal);
        Assert.Equal(["runs"], await ViewSnapshot.RowsAsync(data, "SELECT tablename FROM pg_tables WHERE schemaname = 'public'"));
    }

    /// <summary>A stack that never ran Challenges: the check and the restore both go on without its topic.</summary>
    [Fact]
    public async Task ATopicThatNeverExisted_IsNoProblem()
    {
        var prefix = $"a{Guid.NewGuid():N}.";
        await Topics.EnsureAsync(stack.KafkaBootstrap, prefix);   // the three run topics only
        var facts = Scenario.Build().Stream.Facts;
        await Topics.ProduceAsync(stack.KafkaBootstrap, prefix, facts);
        await FillLakeAsync(ReadTopics(prefix, facts.Count, Names[..3]), share: 1);
        var kafka = Topics.Options(stack.KafkaBootstrap, prefix);
        using var store = new S3LakeStore(lake.Options);
        var check = new LakeCheck(new LakeReader(store, lake.Options), kafka, TimeProvider.System);

        var report = await check.RunAsync([.. Names.Select(n => prefix + n)], Ct);
        Assert.Empty(report.Problems);
        Assert.Equal(2, report.Notes.Count(n => n.Contains("does not exist", StringComparison.Ordinal)));
        Assert.False((await check.RunAsync(["wrong." + Names[0]], Ct)).Complete);

        var (exit, output) = await RestoreAsync(prefix, await stack.NewDatabaseAsync());
        Assert.True(exit == LakeRestoreCommand.Restored, output);
    }

    /// <summary>F7, in the last group's topic: the groups before it are whole, and still nothing is committed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restore_WithAHole_StopsAndCommitsNothing(bool insideTheLake)
    {
        var (prefix, records) = await ProducedAsync();
        var holed = records.Where(r => r.Topic == prefix + ChallengeFactTopics.ChallengeFacts).GroupBy(r => r.TopicPartition).MaxBy(g => g.Count())!;
        Assert.True(holed.Count() >= 4);
        await FillLakeAsync(records.Where(r => r.TopicPartition != holed.Key), share: 1);
        var held = holed.OrderBy(r => r.Offset.Value).ToList();
        await lake.FlushAsync(held[..1]);
        if (insideTheLake)
        {
            await lake.FlushAsync(held[3..]);
        }
        else
        {
            using var admin = Admin();
            await admin.DeleteRecordsAsync([new TopicPartitionOffset(holed.Key, 3)]);
        }

        var (exit, output) = await RestoreAsync(prefix, await stack.NewDatabaseAsync());

        Assert.Equal(LakeRestoreCommand.Stopped, exit);
        Assert.Contains($"{holed.Key.Topic}/{holed.Key.Partition.Value}", output, StringComparison.Ordinal);
        Assert.Contains("offsets 1 to 2 are missing", output, StringComparison.Ordinal);
        Assert.Empty(await CommittedAsync(prefix));
    }

    /// <summary>A fact the handler cannot read is parked, as the live loop does; its dead letter is not produced again (DL9: no write to Kafka).</summary>
    [Fact]
    public async Task Restore_ParksAPoisonFact_WithoutADeadLetter()
    {
        var economy = new EconomyStream();
        var player = Guid.NewGuid();
        economy.Credit(player, 5);
        var poison = economy.Credit(player, 5);
        economy.Facts[^1] = poison with { Envelope = (FactEnvelope<GemsCredited>)poison.Envelope with { SchemaVersion = 2 } };
        economy.Credit(player, 5);
        var prefix = $"a{Guid.NewGuid():N}.";
        await Topics.EnsureAsync(stack.KafkaBootstrap, prefix, economy: true);
        await Topics.ProduceAsync(stack.KafkaBootstrap, prefix, economy.Facts);
        await FillLakeAsync(ReadTopics(prefix, 3), share: 1);
        var database = await stack.NewDatabaseAsync();

        var (exit, output) = await RestoreAsync(prefix, database);

        Assert.True(exit == LakeRestoreCommand.Restored, output);
        Assert.Contains("1 parked, 2 processed", output, StringComparison.Ordinal);
        await using var data = Npgsql.NpgsqlDataSource.Create(database);
        Assert.Equal([$"{poison.EventId}|1"], await ViewSnapshot.RowsAsync(data, "SELECT concat_ws('|', event_id, attempts) FROM economy_parked_events"));
        Assert.Equal(2, await ViewSnapshot.CountAsync(data, "SELECT count(*) FROM gem_credits"));
        using var admin = Admin();
        var end = await admin.ListOffsetsAsync([new TopicPartitionOffsetSpec
        {
            TopicPartition = new TopicPartition(prefix + FactTopics.AnalyticsDeadLetter, 0), OffsetSpec = OffsetSpec.Latest(),
        }]);
        Assert.Equal(0, end.ResultInfos.Single().TopicPartitionOffsetError.Offset.Value);
    }

    /// <summary>The service's binary with the option, as <c>tools/analytics_rebuild.sh</c> runs it.</summary>
    private async Task<(int Exit, string Output)> RestoreAsync(string prefix, string database)
    {
        var start = new ProcessStartInfo("dotnet", ["Rpg.Analytics.dll", LakeRestoreCommand.Option])
        {
            WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Testing", ["ConnectionStrings__Analytics"] = database, ["ConnectionStrings__Redis"] = StackFixture.Unreachable.Redis,
            ["Kafka__BootstrapServers"] = stack.KafkaBootstrap, ["Kafka__TopicPrefix"] = prefix, ["Auth__Authority"] = TestTokens.Issuer,
            ["Lake__ServiceUrl"] = lake.Options.ServiceUrl, ["Lake__AccessKey"] = lake.Options.AccessKey, ["Lake__SecretKey"] = lake.Options.SecretKey,
            ["Lake__RestoreBatchSize"] = "10", ["Logging__LogLevel__Default"] = "Warning",
        })
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            return (process.ExitCode, await output + await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    /// <summary>Two more players' runs and three players' economy and challenge facts, at the golden stream's time.</summary>
    private static List<StreamFact> OtherFacts(DateTimeOffset now)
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

    private async Task<(string Prefix, List<ConsumeResult<byte[], byte[]>> Records)> ProducedAsync()
    {
        var prefix = $"a{Guid.NewGuid():N}.";
        await Topics.EnsureAsync(stack.KafkaBootstrap, prefix, economy: true);
        var facts = OtherFacts(DateTimeOffset.UtcNow);
        await ProduceAsync(prefix, [], facts);
        return (prefix, ReadTopics(prefix, facts.Count));
    }

    private async Task ProduceAsync(string prefix, IEnumerable<FactMessage> golden, IEnumerable<StreamFact> facts)
    {
        using (var producer = new ProducerBuilder<byte[], byte[]>(KafkaClients.Producer(Topics.Options(stack.KafkaBootstrap, prefix), "test-relay")).Build())
        {
            foreach (var message in golden)
            {
                await Topics.ProduceAsync(producer, prefix, message.Name, message.Key!, message.Value, message.Headers);
            }
        }

        await Topics.ProduceAsync(stack.KafkaBootstrap, prefix, facts);
    }

    private List<ConsumeResult<byte[], byte[]>> ReadTopics(string prefix, int expected, string[]? names = null)
    {
        using var consumer = new ConsumerBuilder<byte[], byte[]>(new ConsumerConfig
        {
            BootstrapServers = stack.KafkaBootstrap, GroupId = "reader-" + Guid.NewGuid().ToString("N"), AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
        }).Build();
        consumer.Subscribe((names ?? Names).Select(n => prefix + n));
        var records = new List<ConsumeResult<byte[], byte[]>>();
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (records.Count < expected && DateTime.UtcNow < deadline)
        {
            if (consumer.Consume(TimeSpan.FromMilliseconds(250)) is { Message: not null } record)
            {
                records.Add(record);
            }
        }

        consumer.Close();
        Assert.Equal(expected, records.Count);
        return records;
    }

    /// <summary>The first <paramref name="share"/> of every partition, in files of seven records that overlap by two, as a restarted sink leaves them.</summary>
    private async Task FillLakeAsync(IEnumerable<ConsumeResult<byte[], byte[]>> records, double share)
    {
        foreach (var partition in records.GroupBy(r => r.TopicPartition))
        {
            var held = partition.OrderBy(r => r.Offset.Value).Take((int)Math.Ceiling(partition.Count() * share)).ToList();
            for (var start = 0; start < held.Count; start += 5)
            {
                await lake.FlushAsync(held[start..Math.Min(start + 7, held.Count)]);
            }
        }
    }

    private async Task<Dictionary<string, List<string>>> SnapshotAsync(AnalyticsFactory factory, DateTimeOffset now)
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

    private async Task WaitForLagZeroAsync(string prefix, int facts) => await Eventually.TrueAsync(async () =>
        (await CommittedAsync(prefix)).Values.Sum() == facts, "every group is at the end of its topics");

    private async Task<Dictionary<TopicPartition, long>> CommittedAsync(string prefix)
    {
        using var admin = Admin();
        var committed = new Dictionary<TopicPartition, long>();
        foreach (var group in Groups)
        {
            var result = await admin.ListConsumerGroupOffsetsAsync([new ConsumerGroupTopicPartitions(prefix + group, null)]);
            foreach (var partition in result.Single().Partitions.Where(p => p.Offset.Value >= 0))
            {
                committed[partition.TopicPartition] = partition.Offset.Value;
            }
        }

        return committed;
    }

    private IAdminClient Admin() => new AdminClientBuilder(new AdminClientConfig { BootstrapServers = stack.KafkaBootstrap }).Build();
}
